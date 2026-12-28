using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Carina.PixelViewer.ViewModels;
using global::Cis.Batch;
using global::Cis.Codecs;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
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
	readonly Workspace? workspace;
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

	internal AnalysisWindow(Workspace? workspace, string? project = null, string? settingsPath = null)
	{
		if (settingsPath is not null)
			this.settingsFolder = settingsPath;
		this.workspace = workspace;
		AvaloniaXamlLoader.Load(this);
		this.grid = this.Get<DataGrid>("Grid");
		this.canvas = this.Get<FrameCanvas>("CanvasB");
		this.reference = this.Get<FrameCanvas>("CanvasA");
		this.SetChoices("Scope", [ "整个项目", "当前筛选", "选中行", "已标注", "本页" ]);
		this.SetChoices("Group", [ "全部", "RAW", "JPEG", "PNG", "FAIL", "PASS", "仅统计", "坏线或大簇", "待处理", "已标注", "翻判", "变化", "重复" ]);
		this.SetChoices("Plane", [ "原图", "R", "Gr", "Gb", "B" ]);
		this.SetChoices("Kinds", [ "全部缺陷", "坏点 / 图像异常点", "坏列 / 疑似竖纹", "坏行 / 疑似横纹", "簇", "亮点", "暗点", "剔线点" ]);
		this.SetChoices("ReviewLabel", [ "确认异常", "疑似误报", "需复测", "纹理干扰", "疑似脏污", "已确认正常" ]);
		this.Get<TextBox>("Reviewer").Text = Environment.UserName;
		this.SetupColumns();
		this.SetupPreview();
		this.Get<ComboBox>("Group").SelectionChanged += async (_, _) =>
		{
			if (!this.binding && this.catalog is not null)
				await this.GuardAsync(() => this.RefreshAsync(true));
		};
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
			if (index >= 0)
				this.draft = Recipe.Parse(this.runs[index].Json);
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
			e.DragEffects = e.DataTransfer.TryGetFiles() is not null && this.operation is null ? DragDropEffects.Copy : DragDropEffects.None;
			e.Handled = true;
		});
		this.AddHandler(DragDrop.DropEvent, async (_, e) =>
		{
			e.Handled = true;
			var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
			if (paths is { Length: > 0 } && this.operation is null)
				await this.GuardAsync(() => this.ImportAsync(paths));
		});
		this.AddHandler(KeyDownEvent, this.OnShortcut, RoutingStrategies.Tunnel);
		this.Opened += async (_, _) =>
		{
			await this.GuardAsync(async () =>
			{
				var recent = Path.Combine(this.settingsFolder, "recent.txt");
				if (File.Exists(recent))
					this.Get<TextBlock>("Recent").Text = "上次项目  " + File.ReadAllText(recent);
				if (project is not null)
					await this.OpenAsync(project);
			});
		};
		this.Closing += (_, e) =>
		{
			this.preview?.Cancel();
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
			this.engine?.Dispose();
			this.catalog?.Dispose();
			++this.request;
		};
	}

	internal Catalog? Project => this.catalog;
	internal long SelectedRun => this.runId;

	Filter ActiveFilter => this.filter with
	{
		Text = this.Get<TextBox>("Search").Text?.Trim() ?? "",
		Group = this.Get<ComboBox>("Group").SelectedItem?.ToString() ?? "全部",
		Site = this.Get<TextBox>("Site").Text?.Trim(), Compare = this.runId == 0 ? 0 : this.compareId,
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
		this.draft = b;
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
		this.Get<Button>("Cancel").IsEnabled = true;
		this.Get<Button>("Pause").IsEnabled = this.engine is not null;
		this.Get<ProgressBar>("Progress").IsIndeterminate = true;
		try
		{
			await Task.Run(() => work(stop.Token), stop.Token);
		}
		finally
		{
			this.operation = null;
			this.Get<Button>("Cancel").IsEnabled = false;
			this.Get<Button>("Pause").IsEnabled = false;
			this.Get<Button>("Pause").Content = "暂停";
			this.Get<ProgressBar>("Progress").IsIndeterminate = false;
			if (this.closing)
				this.Close();
		}
	}

	// Report failures at the event boundary. The worker preserves any committed measurements.
	async Task GuardAsync(Func<Task> work)
	{
		try
		{
			await work();
		}
		catch (OperationCanceledException)
		{
			if (!this.closing && this.catalog is not null)
				await this.LoadRunsAsync();
			this.Message("操作已停止，已提交的帧可复用。");
		}
		catch (Exception ex)
		{
			this.Message(ex.GetBaseException().Message);
			if (this.catalog is not null && !this.closing && this.operation is null)
				await this.LoadRunsAsync();
		}
	}

	async Task ImportAsync(string[] paths)
	{
		if (this.catalog is null)
		{
			var folder = await this.PickFolderAsync("选择保存新项目的位置");
			if (folder is null)
				return;
			await this.OpenAsync(Path.Combine(folder, $"CIS-{DateTime.Now:yyyyMMdd-HHmmss}"));
		}
		var db = this.catalog!;
		this.runId = 0;
		this.compareId = 0;
		if (this.draft.RecipeId.StartsWith("DEMO_", StringComparison.Ordinal))
			this.draft = new();
		this.Message("正在建立索引…");
		this.ResetFilter();
		await this.BusyAsync(ct =>
		{
			new Library(db).Import(paths, n => Dispatcher.UIThread.Post(() =>
			{
				this.Message($"已索引 {n:N0} 个文件");
				if (n == PageSize)
					_ = this.RefreshAsync(true);
			}), ct);
			return Task.CompletedTask;
		});
		await this.LoadRunsAsync();
		this.Message("索引已更新。选择 RAW 后可在“方案与模板”中确认识别建议。");
	}

	async Task LoadRunsAsync()
	{
		if (this.catalog is not { } db || this.closing)
			return;
		this.runs = await Task.Run(db.Runs);
		this.binding = true;
		this.SetChoices("Runs", [ "文件索引", ..this.runs.Select(r => r.Display) ], this.runs.ToList().FindIndex(r => r.Id == this.runId) + 1);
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
		if (name == "Cancel")
		{
			this.operation?.Cancel();
			return;
		}
		if (name == "Pause")
		{
			this.engine?.TogglePause();
			button.Content = this.engine?.Paused == true ? "继续" : "暂停";
			return;
		}
		if (this.operation is not null && name is not ("Refresh" or "Prev" or "Next" or "First" or "Fit" or "Gain" or "NextDefect" or "PrevDefect"))
		{
			this.Message("请在当前操作结束后再执行此项。");
			return;
		}
		await this.GuardAsync(async () =>
		{
			switch (name)
			{
				case "NewStart":
				case "New":
					var folder = await this.PickFolderAsync("选择新项目的上级目录");
					if (folder is not null)
						await this.OpenAsync(Path.Combine(folder, $"CIS-{DateTime.Now:yyyyMMdd-HHmmss-fff}"));
					return;
				case "OpenStart":
				case "Open":
					var path = await this.PickFolderAsync("选择含 catalog.sqlite 的项目目录");
					if (path is null)
						return;
					if (!File.Exists(Path.Combine(path, "catalog.sqlite")))
						throw new InvalidDataException("目录中没有 catalog.sqlite。新建项目请使用“新建项目”。");
					await this.OpenAsync(path);
					return;
				case "Demo":
					await this.RunDemoAsync();
					return;
				case "Add":
					var root = await this.PickFolderAsync("添加图像目录");
					if (root is not null)
						await this.ImportAsync([ root ]);
					return;
				case "Files":
					var selected = await this.StorageProvider.OpenFilePickerAsync(new()
					{
						Title = "选择图像", AllowMultiple = true,
						FileTypeFilter = [ new("图像") { Patterns = [ "*.raw", "*.bin", "*.jpg", "*.jpeg", "*.png" ] } ],
					});
					if (selected.Count > 0)
						await this.ImportAsync(selected.Select(i => i.TryGetLocalPath()).OfType<string>().ToArray());
					return;
			}
			if (this.catalog is not { } db)
			{
				this.Message("请先新建、打开项目或体验示例。");
				return;
			}
			switch (name)
			{
				case "Rescan":
					await this.BusyAsync(token =>
					{
						new Library(db).Rescan(null, token);
						return Task.CompletedTask;
					});
					this.runId = this.compareId = 0;
					await this.LoadRunsAsync();
					this.Message("增量扫描完成，历史版本仍可查看。");
					break;
				case "Tools": await this.ToolsAsync(); break;
				case "Views": await this.FiltersAsync(); break;
				case "Settings": await this.EditRecipeAsync(); break;
				case "Analyze": case "Judge": case "Resume": await this.StartAsync(name); break;
				case "Export": await this.ExportAsync(); break;
				case "SaveReview": await this.ReviewAsync(); break;
				case "Refresh": await this.RefreshAsync(true); break;
				case "First": this.page = 0; await this.RefreshAsync(false); break;
				case "Prev": this.page = Math.Max(0, this.page - 1); await this.RefreshAsync(false); break;
				case "Next":
					if ((this.page + 1) * PageSize < this.count)
						++this.page;
					await this.RefreshAsync(false);
					break;
				case "Layout":
					this.imageFirst = !this.imageFirst;
					this.Get<Grid>("Panes").ColumnDefinitions = new(this.imageFirst ? "360,9,*" : "*,9,405");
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
		if (e.Key == Key.Enter && (e.Source == this.Get<TextBox>("Search") || e.Source == this.Get<TextBox>("Site")))
		{
			e.Handled = true;
			await this.GuardAsync(() => this.RefreshAsync(true));
			return;
		}
		if (e.Source is TextBox or ComboBox || e.KeyModifiers.HasFlag(KeyModifiers.Control))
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

	internal async Task OpenAsync(string path)
	{
		if (this.catalog?.Folder.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) == true)
			return;
		var next = await Task.Run(() => new Catalog(path));
		this.preview?.Cancel();
		this.engine?.Dispose();
		this.catalog?.Dispose();
		this.catalog = next;
		this.engine = new(next);
		this.Get<Border>("Welcome").IsVisible = false;
		this.Get<TextBlock>("ProjectPath").Text = path;
		ToolTip.SetTip(this.Get<TextBlock>("ProjectPath"), path);
		this.Title = $"CIS Desk  ·  {Path.GetFileName(path)}";
		this.ResetFilter();
		var latest = await Task.Run(() => next.Runs().FirstOrDefault());
		this.runId = latest?.Id ?? 0;
		this.compareId = latest?.Parent ?? 0;
		this.draft = latest is null ? new() : Recipe.Parse(latest.Json);
		await this.LoadRunsAsync();
		Directory.CreateDirectory(this.settingsFolder);
		await File.WriteAllTextAsync(Path.Combine(this.settingsFolder, "recent.txt"), path, CancellationToken.None);
		this.Message(latest?.State is "已取消" or "中断" ? "上次分析未完成，可点击“恢复”。" : "拖入文件夹或多选文件，原图保持只读。");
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
		var requested = this.request + 1;
		this.request = requested;
		var filter = this.ActiveFilter;
		var id = this.runId;
		var offset = this.page * PageSize;
		var previous = (this.grid.SelectedItem as ResultRow)?.Id;
		var data = await Task.Run(() =>
		{
			var result = db.Query(id, filter, offset);
			var rates = string.Join("     ", db.Rates(id).Select(g =>
			{
				var judged = g.Pass + g.Fail;
				var rate = judged > 0 ? $"{g.Pass}/{judged}  {(double)g.Pass / judged:P1}" : "—";
				var scene = g.Scene switch { "flat" => "亮场", "dark" => "暗场", "unknown" => "未指定", _ => "" };
				return g.Expected == 0 ? $"{g.Type} {scene}  {g.Total} 项 · 不判退" : $"{g.Type} {scene}   通过 {rate}   覆盖 {judged}/{g.Expected}";
			}));
			return (result.Rows, result.Count, rates);
		});
		if (requested != this.request)
			return;
		this.count = data.Count;
		this.current = data.Rows;
		this.grid.ItemsSource = data.Rows;
		this.grid.SelectedItem = data.Rows.FirstOrDefault(r => r.Id == previous) ?? data.Rows.FirstOrDefault();
		this.Get<TextBlock>("Count").Text = $"{data.Count:N0} 项";
		this.Get<TextBlock>("Rates").Text = data.rates.Length == 0 ? "文件索引   ·   RAW 模板确认后才能测量，普通图像默认只统计。" : data.rates;
		this.Get<TextBlock>("DraftName").Text = "草稿  " + this.draft.RecipeId;
		this.Get<TextBlock>("Page").Text = $"{this.page + 1} / {Math.Max(1, (this.count + PageSize - 1) / PageSize)}";
		this.Get<Button>("Resume").IsEnabled = this.runs.Any(r => r.Id == id && (r.State is "已取消" or "中断"));
		this.Get<Button>("Judge").IsEnabled = id > 0;
		this.Get<Button>("Export").IsEnabled = id > 0;
	}

	void ResetFilter()
	{
		this.filter = new();
		this.binding = true;
		this.Get<TextBox>("Search").Text = "";
		this.Get<TextBox>("Site").Text = "";
		this.Get<ComboBox>("Group").SelectedIndex = 0;
		this.binding = false;
	}

	void SetChoices(string name, string[] options, int index = 0)
	{
		var combo = this.Get<ComboBox>(name);
		combo.ItemsSource = options;
		combo.SelectedIndex = options.Length > 0 ? index : -1;
	}
}
