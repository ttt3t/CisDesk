using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Carina.PixelViewer.ViewModels;
using global::Cis.Batch;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Local analysis workspace, shared by PixelViewer and the standalone offline launcher.
/// </summary>
sealed partial class AnalysisWindow : Window
{
	const int PageSize = 200;

	readonly DataGrid grid;
	readonly FrameCanvas canvas;
	readonly FrameCanvas reference;
	readonly string settingsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CisDesk");
	Catalog? catalog;
	BatchEngine? engine;
	CancellationTokenSource? operation;
	bool closing;
	bool binding;
	long runId;
	long compareId;
	int page;
	int count;
	int request;
	Filter filter = new();
	Recipe draft = new();
	IReadOnlyList<BatchRun> runs = [];
	List<ResultRow> current = [];
	int workers = 2;
	bool excel = true;
	bool overlays;
	bool imageFirst;

	internal AnalysisWindow(Workspace? workspace, string? project = null, string? settingsPath = null, string[]? inputs = null)
	{
		if (settingsPath is not null)
			this.settingsFolder = settingsPath;
		AvaloniaXamlLoader.Load(this);
		this.grid = this.Get<DataGrid>("Grid");
		this.canvas = this.Get<FrameCanvas>("CanvasB");
		this.reference = this.Get<FrameCanvas>("CanvasA");
		this.SetChoices("Scope", [ "整个项目", "当前筛选", "选中行", "已标注", "本页" ]);
		this.SetChoices("Plane", [ "原图", "R", "Gr", "Gb", "B" ]);
		this.SetChoices("Kinds", [ "全部缺陷", "坏点 / 图像异常点", "坏列 / 疑似竖纹", "坏行 / 疑似横纹", "簇", "亮点", "暗点", "剔线点" ]);
		this.SetChoices("ReviewLabel", [ "确认异常", "疑似误报", "需复测", "纹理干扰", "疑似脏污", "已确认正常" ]);
		this.Get<TextBox>("Reviewer").Text = Environment.UserName;
		this.SetupColumns();
		this.Get<ComboBox>("Scope").SelectionChanged += (_, _) => this.SelectionInfo();
		this.Get<ComboBox>("Scope").SelectedIndex = 1;
		this.SetupPreview();
		this.Get<ComboBox>("Runs").SelectionChanged += async (_, _) =>
		{
			if (this.binding)
				return;
			var index = this.Get<ComboBox>("Runs").SelectedIndex - 1;
			this.runId = index >= 0 ? this.runs[index].Id : 0;
			if (this.runId == 0 || this.runId == this.compareId)
			{
				this.binding = true;
				this.Get<ComboBox>("Compare").SelectedIndex = 0;
				this.compareId = 0;
				this.binding = false;
			}
			await this.GuardAsync(() => this.RefreshAsync(true));
		};
		this.Get<ComboBox>("Compare").SelectionChanged += async (_, _) =>
		{
			if (this.binding)
				return;
			var index = this.Get<ComboBox>("Compare").SelectedIndex - 1;
			this.compareId = index >= 0 ? this.runs[index].Id : 0;
			await this.GuardAsync(() => this.RefreshAsync(true));
		};
		DragDrop.SetAllowDrop(this, true);
		this.AddHandler(DragDrop.DragOverEvent, (_, e) =>
		{
			e.DragEffects = e.DataTransfer.TryGetFiles() is not null ? DragDropEffects.Copy : DragDropEffects.None;
			e.Handled = true;
		});
		this.AddHandler(DragDrop.DropEvent, async (_, e) =>
		{
			e.Handled = true;
			var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
			if (paths is not { Length: > 0 })
				return;
			if (this.operation is null)
				await this.GuardAsync(() => this.OpenInputsAsync(paths));
			else
			{
				this.queuedInputs.UnionWith(paths);
				this.Message($"已排入下次扫描 {this.queuedInputs.Count} 个路径，本次任务范围不变。");
			}
		});
		var recent = this.Get<ListBox>("RecentProjects");
		recent.SelectionChanged += (_, _) =>
		{
			this.Get<Button>("OpenRecent").IsEnabled = recent.SelectedItem is not null;
			this.Get<TextBlock>("RecentHint").Text = recent.SelectedItem is null ? "" : "单击或按住鼠标拖动选择，双击或按 Enter 打开。";
		};
		recent.AddHandler(PointerMovedEvent, (_, e) =>
		{
			if (!e.GetCurrentPoint(recent).Properties.IsLeftButtonPressed || e.Source is not Visual sender
				|| sender.FindAncestorOfType<ScrollBar>(true) is not null)
				return;
			if (recent.InputHitTest(e.GetPosition(recent)) is Visual hit && hit.FindAncestorOfType<ListBoxItem>(true) is { DataContext: ProjectHistory item })
				recent.SelectedItem = item;
		}, RoutingStrategies.Tunnel);
		recent.DoubleTapped += async (_, e) =>
		{
			if (e.Source is Visual hit && hit.FindAncestorOfType<ListBoxItem>(true) is not null)
				await this.GuardAsync(this.OpenRecentAsync);
		};
		this.AddHandler(KeyDownEvent, this.OnShortcut, RoutingStrategies.Tunnel);
		this.Opened += async (_, _) =>
		{
			await this.GuardAsync(async () =>
			{
				if (project is not null)
					await this.OpenAsync(project);
				else if (inputs is { Length: > 0 })
					await this.OpenInputsAsync(inputs.Where(s => File.Exists(s) || Directory.Exists(s)).ToArray());
				if (this.catalog is null)
				{
					var history = await Task.Run(() => ProjectHistory.Load(this.settingsFolder), CancellationToken.None);
					recent.ItemsSource = history;
					recent.SelectedIndex = history.Length == 0 ? -1 : 0;
					this.Get<TextBlock>("NoRecent").IsVisible = history.Length == 0;
					this.Get<TextBlock>("RecentCount").Text = history.Length.ToString();
				}
			});
		};
		this.Closing += (_, e) =>
		{
			this.preview?.Cancel();
			this.rendering?.Cancel();
			if (this.operation is not null)
			{
				this.closing = true;
				e.Cancel = true;
				this.operation.Cancel();
			}
		};
		this.Closed += (_, _) =>
		{
			this.canvas.Clear();
			this.reference.Clear();
			this.query?.Cancel();
			this.engine?.Dispose();
			foreach (var viewer in this.Viewers.ToArray())
				viewer.Close();
			if (!this.full)
				this.catalog?.Dispose();
			++this.request;
		};
	}

	internal Catalog? Project => this.catalog;
	internal long SelectedRun => this.runId;

	Filter ActiveFilter => this.filter with
	{
		Compare = this.runId == 0 ? 0 : this.compareId,
	};

	async Task RunDemoAsync()
	{
		var path = Path.Combine(this.settingsFolder, "Examples", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
		await this.CreateDemoAsync(path);
	}

	internal async Task CreateDemoAsync(string path)
	{
		var source = Path.Combine(AppContext.BaseDirectory, "Cis.Examples");
		var a = Recipe.Parse(File.ReadAllText(Path.Combine(source, "DEMO_FLAT_A.json")));
		var b = Recipe.Parse(File.ReadAllText(Path.Combine(source, "DEMO_FLAT_B.json")));
		await this.OpenAsync(path);
		await this.BusyAsync(async token =>
		{
			new Library(this.catalog!).Import([ Path.Combine(source, "samples") ], null, token);
			var files = this.catalog!.Query(0, new(), 0, -1).Rows;
			var first = this.catalog.Begin(a, files, 0);
			await this.engine!.RunAsync(first, 2, null, token);
			var second = this.catalog.Begin(b, files, first);
			await this.engine.RunAsync(second, 2, null, token);
			this.compareId = first;
			this.runId = second;
		});
		this.catalog!.SetDefault(b.Input);
		this.catalog.Confirm(this.catalog.Query(0,new(Group:"RAW")).Rows,null,"flat");
		this.draft = this.catalog.SaveTests(b);
		await this.LoadRunsAsync();
		this.grid.SelectedItem = this.current.FirstOrDefault(it => it.Name == "A2.raw");
		this.Message("已实算示例 A、B。A2 的第 62 列在 B 中消失，切到 A 查看原始坏列。");
	}

	async Task BusyAsync(Func<CancellationToken, Task> work)
	{
		if (this.operation is not null)
			return;
		using var stop = new CancellationTokenSource();
		this.operation = stop;
		this.Get<Button>("Cancel").IsVisible = this.Get<Button>("Pause").IsVisible = true;
		this.Get<Button>("Pause").IsEnabled = this.engine is not null;
		this.Get<ProgressBar>("Progress").IsIndeterminate = true;
		try
		{
			await Task.Run(() => work(stop.Token), stop.Token);
		}
		finally
		{
			this.operation = null;
			this.Get<Button>("Cancel").IsVisible = this.Get<Button>("Pause").IsVisible = false;
			this.Get<Button>("Pause").IsEnabled = false;
			this.Get<Button>("Pause").Content = "暂停";
			this.Get<ProgressBar>("Progress").IsIndeterminate = false;
			if (this.closing)
				this.Close();
			else if (this.queuedInputs.Count > 0)
			{
				Dispatcher.UIThread.Post(async () =>
				{
					if (this.closing || this.operation is not null)
						return;
					var paths = this.queuedInputs.ToArray();
					this.queuedInputs.Clear();
					await this.GuardAsync(() => this.OpenInputsAsync(paths));
				}, DispatcherPriority.Background);
			}
		}
	}

	// A failed result query must not be repeated unguarded from an async UI event.
	async Task GuardAsync(Func<Task> work)
	{
		try
		{
			await work();
			return;
		}
		catch (OperationCanceledException)
		{
			this.Message("操作已停止，已提交的帧可复用。");
		}
		catch (Exception ex)
		{
			this.ReportFailure(ex, "工作台操作");
			return;
		}
		if (this.catalog is null || this.closing)
			return;
		try
		{
			await this.LoadRunsAsync();
		}
		catch (Exception ex)
		{
			this.ReportFailure(ex, "停止后刷新结果");
		}
	}

	void ReportFailure(Exception error, string stage)
	{
		var logged = DeskLog.Write(this.settingsFolder,stage,this.runId,error:error);
		if (this.closing)
			return;
		// Never show a prior run's labels or preview under the newly selected version.
		if (this.current.Any(r => r.RunId != this.runId))
		{
			this.binding = true;
			this.grid.ItemsSource = null;
			this.current = [];
			this.count = 0;
			this.Get<Button>("Export").IsEnabled = false;
			this.Get<TextBlock>("Count").Text = "加载失败";
			this.Get<TextBlock>("Rates").Text = "可切换回文件索引";
			this.picked.Clear();
			this.SelectionInfo();
			_ = this.PreviewAsync(null);
		}
		this.binding = false;
		var button = this.Get<Button>("Diagnostics");
		button.Content = "查看错误日志";
		button.Foreground = Avalonia.Media.Brushes.Firebrick;
		this.Message($"{stage}失败 · {error.GetBaseException().Message}   ·   {(logged ? "请查看本地错误日志" : "日志目录不可写")}");
	}

	async Task ImportAsync(string[] paths)
	{
		if (this.catalog is null)
		{
			if (paths.Length == 0)
				return;
			await this.OpenAsync(Path.Combine(this.settingsFolder, "Projects", $"CIS-{DateTime.Now:yyyyMMdd-HHmmss-fff}"));
		}
		this.runId = 0;
		this.compareId = 0;
		this.Message("正在建立索引…");
		this.ResetFilter();
		await this.ScanAsync(paths, false);
	}

	async Task LoadRunsAsync()
	{
		if (this.catalog is not { } db || this.closing)
			return;
		this.runs = await Task.Run(db.Runs);
		this.binding = true;
		this.SetChoices("Runs", [ "文件索引", ..this.runs.Select(r => r.State == "已完成" ? $"#{r.Id}  {r.Title}" : r.Display) ], this.runs.ToList().FindIndex(r => r.Id == this.runId) + 1);
		this.SetChoices("Compare", [ "不比较", ..this.runs.Select(r => $"#{r.Id}  {r.Title}") ], this.runs.ToList().FindIndex(r => r.Id == this.compareId) + 1);
		this.binding = false;
		await this.RefreshAsync(true);
	}

	void Message(string text)
	{
		var block = this.Get<TextBlock>("Status");
		block.Text = text;
		ToolTip.SetTip(block, text);
	}

	async void OnAction(object? sender, RoutedEventArgs e)
	{
		if (sender is not Button button)
			return;
		var name = button.Name;
		if (name == "Diagnostics")
		{
			await this.GuardAsync(this.ShowDiagnosticsAsync);
			return;
		}
		if (name == "Cancel")
		{
			this.operation?.Cancel();
			return;
		}
		if (name == "Pause")
		{
			if (this.scanning && !this.autoRunning)
			{
				if (this.scanGate.IsSet)
					this.scanGate.Reset();
				else
					this.scanGate.Set();
				button.Content = this.scanGate.IsSet ? "暂停" : "继续扫描";
				return;
			}
			this.engine?.TogglePause();
			button.Content = this.engine?.Paused == true ? "继续" : "暂停";
			return;
		}
		if (this.operation is not null && name is not ("Views" or "Reset" or "Full" or "Actual" or "Direct" or "LayerMenu" or "NextImage" or "PrevImage" or "Prev" or "Next" or "First" or "Fit" or "Gain" or "NextDefect" or "PrevDefect"))
		{
			this.Message("请在当前操作结束后再执行此项。");
			return;
		}
		await this.GuardAsync(async () =>
		{
			switch (name)
			{
				case "OpenRecent":
					await this.OpenRecentAsync();
					return;
				case "OpenStart":
				case "Open":
					var path = await this.PickFolderAsync("选择图像文件夹或已有项目目录");
					if (path is not null)
						await this.OpenInputsAsync([ path ]);
					return;
				case "Demo":
					await this.RunDemoAsync();
					return;
				case "Add":
					var root = await this.PickFolderAsync("添加图像目录");
					if (root is not null)
						await this.ImportAsync([ root ]);
					return;
				case "PickFiles":
				case "Files":
					var selected = await this.StorageProvider.OpenFilePickerAsync(new()
					{
						Title = "选择图像", AllowMultiple = true,
						FileTypeFilter = [ new("图像") { Patterns = [ "*.raw", "*.raw8", "*.raw10", "*.raw12", "*.raw14", "*.raw16", "*.bayer", "*.bggr", "*.gbrg", "*.rggb", "*.grbg", "*.bin", "*.jpg", "*.jpeg", "*.png" ] } ],
					});
					if (selected.Count > 0)
						await this.ImportAsync(selected.Select(i => i.TryGetLocalPath()).OfType<string>().ToArray());
					return;
			}
			if (this.catalog is not { } db)
			{
				this.Message("请先打开图像文件夹或体验示例。");
				return;
			}
			switch (name)
			{
				case "Rescan":
					await this.ScanAsync([], false);
					break;
				case "AutoDetect": await this.AutoSettingsAsync(); break;
				case "Recognize": await this.EditPlanAsync(); break;
				case "DraftName": await this.EditPlanAsync("ratio"); break;
				case "Reset":
					this.ResetFilter();
					await this.RefreshAsync(true);
					break;
				case "PickPage": case "PickAll":
					this.binding = true;
					this.grid.SelectAll();
					this.binding = false;
					var active = this.ActiveFilter;
					var selectedId = this.runId;
					var pick = name == "PickPage" ? this.current : await Task.Run(() => db.Query(selectedId, active, 0, -1, false).Rows);
					this.picked.Clear();
					this.picked.UnionWith(pick.Select(r => r.Id));
					this.Get<ComboBox>("Scope").SelectedIndex = 2;
					this.SelectionInfo();
					break;
				case "Direct": case "Actual": case "LayerMenu": case "PrevImage": case "NextImage": case "SaveBase": case "SaveMarks":
					await this.ViewActionAsync(name); break;
				case "Tools": await this.ToolsAsync(); break;
				case "Views": await this.FiltersAsync(); break;
				case "SaveView":
					var view = new DeskDialog("保存当前筛选、排序和列宽", 505, 245);
					var title = new TextBox { PlaceholderText = "视图名称" };
					view.Body.Children.Add(title);
					view.Action("保存", () => view.Close(true), true);
					if (await view.ShowDialog<bool>(this) && !string.IsNullOrWhiteSpace(title.Text))
					{
						db.SaveView(title.Text, this.CaptureFilter());
						this.Message("已保存，可在“视图设置”中调出。");
					}
					break;
				case "Analyze": case "Judge": case "Resume": await this.StartAsync(name); break;
				case "Export": await this.ExportAsync(); break;
				case "SaveReview": await this.ReviewAsync(); break;
				case "First": this.page = 0; await this.RefreshAsync(false); break;
				case "Prev": this.page = Math.Max(0, this.page - 1); await this.RefreshAsync(false); break;
				case "Next":
					if ((this.page + 1) * PageSize < this.count)
						++this.page;
					await this.RefreshAsync(false);
					break;
				case "Layout":
					this.imageFirst = !this.imageFirst;
					this.Get<Grid>("Panes").ColumnDefinitions = new(this.imageFirst ? "565,5,*" : "3*,5,2*");
					this.Get<Button>("DraftName").IsVisible = true;
					button.Content = this.imageFirst ? "列表优先" : "图像优先";
					break;
				case "Full": await this.OpenFullAsync(); break;
				case "PrevDefect": this.Navigate(-1); break;
				case "NextDefect": this.Navigate(1); break;
				case "Fit": this.canvas.Fit(); break;
				case "Gain":
					this.gain = this.gain >= 8 ? 1 : this.gain * 2;
					button.Content = $"{this.gain}×";
					await this.RedrawAsync();
					break;
			}
		});
	}

	async void OnShortcut(object? sender, KeyEventArgs e)
	{
		if (this.catalog is null)
		{
			if (e.Key == Key.Enter && e.Source is not Button)
			{
				e.Handled = true;
				await this.GuardAsync(this.OpenRecentAsync);
			}
			return;
		}
		if ((this.canvas.IsFocused || this.full && e.Source is not (TextBox or ComboBox)) && this.HandleViewKey(e))
			return;
		if (e.Source is TextBox)
			return;
		if (this.grid.IsKeyboardFocusWithin && e.Key is Key.Down or Key.Up && ((e.Key == Key.Down && this.grid.SelectedIndex == this.current.Count - 1) || (e.Key == Key.Up && this.grid.SelectedIndex == 0)))
		{
			e.Handled = true;
			await this.GuardAsync(() => this.MoveFileAsync(e.Key == Key.Down ? 1 : -1));
			return;
		}
		if (e.Source is ComboBox || e.KeyModifiers.HasFlag(KeyModifiers.Control))
			return;
		if (e.Key == Key.F)
		{
			e.Handled = true;
			this.Navigate(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
		}
		else if (e.Key == Key.Enter && this.grid.IsKeyboardFocusWithin)
		{
			e.Handled = true;
			await this.GuardAsync(this.OpenFullAsync);
		}
	}

	// A source folder has a stable local project, even when the originals are read-only.
	internal async Task OpenInputsAsync(string[] paths)
	{
		if (paths is not [var folder] || !Directory.Exists(folder))
		{
			await this.ImportAsync(paths);
			return;
		}
		var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
		if (File.Exists(Path.Combine(source, "catalog.sqlite")))
			await this.OpenAsync(source);
		else
			await this.OpenAsync(ProjectHistory.CatalogFolder(this.settingsFolder, source), source);
	}

	// A missing history item must not create a new empty project.
	async Task OpenRecentAsync()
	{
		if (this.Get<ListBox>("RecentProjects").SelectedItem is not ProjectHistory item)
			return;
		if (!Directory.Exists(item.Folder))
		{
			this.Get<TextBlock>("RecentHint").Text = "目录不可用，请连接原磁盘或用“打开文件夹”选择新的位置。";
			return;
		}
		await this.OpenInputsAsync([ item.Folder ]);
	}

	async Task OpenAsync(string path, string? source = null)
	{
		if (this.full)
			return;
		if (this.catalog?.Folder.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) == true)
		{
			this.ResetFilter();
			this.runId = this.compareId = 0;
			await this.LoadRunsAsync();
			await this.ScanAsync([], true);
			return;
		}
		var next = await Task.Run(() => new Catalog(path));
		this.preview?.Cancel();
		this.engine?.Dispose();
		foreach (var viewer in this.Viewers.ToArray())
			viewer.Close();
		this.catalog?.Dispose();
		this.thumbnails.Clear();
		this.catalog = next;
		this.preference = next.Preference("viewer/" + Environment.UserName) is { } json
			? System.Text.Json.JsonSerializer.Deserialize<ViewerPreference>(json)! : ViewerPreference.Defaults;
		this.engine = new(next);
		this.Get<Border>("Welcome").IsVisible = false;
		this.Get<Border>("TopBar").IsVisible = this.Get<Border>("RunBar").IsVisible = true;
		var display = source ?? path;
		this.Get<TextBlock>("ProjectPath").Text = display;
		ToolTip.SetTip(this.Get<TextBlock>("ProjectPath"), display);
		this.Title = $"CIS Desk  ·  {Path.GetFileName(display)}";
		this.picked.Clear();
		this.selectionKey = "";
		this.selected = null;
		this.ResetFilter();
		var latest = await Task.Run(() => next.Runs().FirstOrDefault());
		this.runId = source is null ? latest?.Id ?? 0 : 0;
		this.compareId = source is null ? latest?.Parent ?? 0 : 0;
		this.draft = next.CurrentPlan();
		await this.LoadRunsAsync();
		await ProjectHistory.RememberAsync(this.settingsFolder, display, CancellationToken.None);
		if (next.Roots().Count > 0)
			await this.ScanAsync([], true);
		else if (source is not null)
			await this.ScanAsync([ source ], false);
		else
			this.Message("可从工具栏添加目录或文件，原图保持只读。");
	}

	async Task<string?> PickFolderAsync(string title)
	{
		var selected = await this.StorageProvider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = false });
		return selected.FirstOrDefault()?.TryGetLocalPath();
	}

	async Task RefreshAsync(bool first)
	{
		if (this.catalog is not { } db)
			return;
		if (first)
			this.page = 0;
		this.query?.Cancel();
		this.query = new();
		var token = this.query.Token;
		var requested = this.request + 1;
		this.request = requested;
		var filter = this.ActiveFilter;
		var id = this.runId;
		var offset = this.page * PageSize;
		var previous = this.selected?.Id;
		var identity = id + System.Text.Json.JsonSerializer.Serialize(filter with { Order = null, Sort = "", Then = "", Descending = false, Reference = null, Visible = null, Widths = null, Collapsed = false });
		if (this.selectionKey != identity)
		{
			if (this.picked.Count > 1)
				this.Message("条件或版本已变化，已清除之前的批量选择。");
			this.picked.Clear();
			if (this.Get<ComboBox>("Scope").SelectedIndex == 2 || filter.Narrowed)
				this.Get<ComboBox>("Scope").SelectedIndex = 1;
			this.selectionKey = identity;
		}
		var data = await Task.Run(() =>
		{
			var result = db.Query(id, filter, offset, ct: token);
			var groups = db.Rates(id);
			var total = groups.Sum(g => g.Total);
			var rates = string.Join("     ", groups.Select(g =>
			{
				var judged = g.Pass + g.Fail;
				var rate = judged > 0 ? $"{g.Pass}/{judged}  {(double)g.Pass / judged:P1}" : "—";
				var scene = g.Scene switch { "flat" => "亮场", "dark" => "暗场", "unknown" => "未指定", _ => "" };
				return g.Expected == 0 ? $"{g.Type} {scene}  {g.Total} 项 · 不判退" : $"{g.Type} {scene}   通过 {rate}   覆盖 {judged}/{g.Expected}";
			}));
			if (id == 0 && !token.IsCancellationRequested)
			{
				var stats = db.ScanStatus();
				total = stats.Total;
				rates = $"已确认 {stats.Ready:N0}    待确认 {stats.Pending:N0}（均值已分场 {stats.Auto:N0}）    异常 {stats.Invalid:N0}";
			}
			return (result.Rows, result.Count, rates, total);
		}).ContinueWith(t => t.IsCanceled || token.IsCancellationRequested ? default : t.GetAwaiter().GetResult(), TaskScheduler.Default);
		if (requested != this.request || token.IsCancellationRequested || data.Rows is null)
			return;
		this.count = data.Count;
		this.current = data.Rows;
		this.filter = filter;
		this.binding = true;
		foreach (var col in this.grid.Columns.Where(c => c.Tag is "ScanMean" or "ScanSaturation" or "CutDn" or "Confidence"))
			col.IsVisible = id == 0 && (filter.Visible is null || filter.Visible.Contains((string)col.Tag!));
		this.FitNameColumn();
		this.grid.ItemsSource = data.Rows;
		var target = this.selectOnPage == 0 ? data.Rows.FirstOrDefault() : this.selectOnPage == 1 ? data.Rows.LastOrDefault()
			: data.Rows.FirstOrDefault(r => r.Id == previous) ?? data.Rows.FirstOrDefault(r => this.picked.Contains(r.Id)) ?? data.Rows.FirstOrDefault();
		this.selectOnPage = -1;
		this.grid.SelectedItem = target;
		foreach (var r in data.Rows.Where(r => this.picked.Contains(r.Id) && r != target))
			this.grid.SelectedItems.Add(r);
		if (target is not null)
			this.grid.ScrollIntoView(target, this.grid.Columns[0]);
		this.binding = false;
		this.SelectionInfo();
		this.SyncFilters();
		this.Get<TextBlock>("EmptyList").IsVisible = data.Rows.Count == 0;
		if (target is null || this.selected?.Id != target.Id || this.selected.RunId != target.RunId || this.selected.Revision != target.Revision
			|| this.selected.Issue != target.Issue || this.selected.Compared != target.Compared || this.selected.Status != target.Status || this.selected.Template != target.Template || this.selected.Label != target.Label || this.previewCompare != filter.Compare || target.RunId == 0)
			_ = this.PreviewAsync(target);
		else
			this.selected = target;
		this.Get<TextBlock>("Count").Text = $"{data.Count:N0} / {data.total:N0}";
		this.Get<TextBlock>("Rates").Text = data.rates;
		ToolTip.SetTip(this.Get<TextBlock>("Rates"), data.rates);
		this.Get<Button>("First").IsEnabled = this.Get<Button>("Prev").IsEnabled = this.page > 0;
		this.Get<Button>("Next").IsEnabled = (this.page + 1) * PageSize < this.count;
		this.UpdateCurrentPlan();
		this.Get<TextBlock>("Page").Text = $"{this.page + 1} / {Math.Max(1, (this.count + PageSize - 1) / PageSize)}";
		this.Get<Button>("Resume").IsVisible = this.runs.Any(r => r.Id == id && (r.State is "已取消" or "中断"));
		this.Get<Button>("Judge").IsVisible = id > 0;
		this.Get<Button>("Export").IsEnabled = this.count > 0;
	}

	void UpdateCurrentPlan()
	{
		var planButton = this.Get<Button>("DraftName");
		planButton.Content = $"当前分析方案  {this.draft.RecipeId}  ·  V{this.draft.Revision}";
		ToolTip.SetTip(planButton, planButton.Content);
		this.Get<Button>("DraftName").IsVisible = true;
	}

	void ResetFilter()
	{
		this.filter = new(Order: this.filter.Order, Visible: this.filter.Visible, Widths: this.filter.Widths);
		this.SyncFilters();
	}

	void SetChoices(string name, string[] options, int index = 0)
	{
		var combo = this.Get<ComboBox>(name);
		combo.ItemsSource = options;
		combo.SelectedIndex = options.Length > 0 ? index : -1;
	}
}
