using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Carina.PixelViewer.Media;
using global::Cis.Batch;
using global::Cis.Codecs;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	readonly ManualResetEventSlim scanGate = new(true);
	readonly HashSet<string> queuedInputs = new(StringComparer.OrdinalIgnoreCase);
	bool scanning;
	bool autoRunning;

	async Task ScanAsync(string[] paths, bool reopening)
	{
		if (this.catalog is not { } db || this.operation is not null)
			return;
		this.scanning = true;
		this.scanGate.Set();
		long lastRun = 0;
		var library = new Library(db, this.scanGate);
		var single = paths.Length == 1 && File.Exists(paths[0]);
		var scanned = 0;
		var alreadyOpen = this.selected?.Id;
		var nextRefresh = Environment.TickCount64;
		void Report(int n)
		{
			var now = Environment.TickCount64;
			if (now < nextRefresh)
				return;
			nextRefresh = now + 650;
			Dispatcher.UIThread.Post(() =>
			{
				if (this.catalog != db || !this.scanning)
					return;
				this.Message($"扫描与逐图识别中   当前阶段 {n:N0} 个文件   ·   已确认项可直接查看。");
				if (this.runId == 0 && this.current.Count == 0)
					_ = this.GuardAsync(() => this.RefreshAsync(true));
			});
		}
		this.Message("正在核对目录…");
		try
		{
			await this.BusyAsync(async ct =>
			{
				if (paths.Length > 0)
					library.Import(paths, Report, ct);
				else
					library.Rescan(Report, ct);
				scanned = db.Query(0, new(), 0, 0).Count;
				if (db.Rules().Any(rule => rule.Automatic))
				{
					this.autoRunning = true;
					lastRun = await library.AutoAnalyzeAsync(this.engine!, this.workers,
						p => Dispatcher.UIThread.Post(() => this.Message($"自动分析 #{p.RunId}   {p.Finished}/{p.Total}  {p.File}")), ct);
				}
			});
		}
		finally
		{
			this.scanning = false;
			this.autoRunning = false;
		}
		if (this.closing)
			return;
		if (!reopening && (alreadyOpen == this.selected?.Id || this.selected is null || lastRun > 0))
		{
			this.runId = lastRun;
			this.compareId = 0;
			await this.LoadRunsAsync();
		}
		else if (lastRun > 0)
			await this.LoadRunsAsync();
		else
			await this.RefreshAsync(false);
		if (single)
		{
			var file = Path.GetFullPath(paths[0]);
			var row = this.current.FirstOrDefault(r => Path.GetFullPath(r.PathName).Equals(file, StringComparison.OrdinalIgnoreCase));
			if (row is not null)
			{
				this.grid.SelectedItem = row;
				if (!this.full)
					await this.OpenFullAsync();
			}
		}
		this.Message($"扫描完成   项目 {scanned:N0} 项   ·   跳过 {library.SkippedFiles:N0} 个非图像或不支持的文件   ·   右键列头筛选，双击文件查看大图");
	}

	async Task ConfirmGroupAsync(bool sceneOnly)
	{
		if (this.catalog is not { } db || this.operation is not null)
			return;
		var selectedIds = this.picked.Count > 0 ? this.picked.ToHashSet() : new HashSet<long> { this.selected?.Id ?? 0 };
		var library = new Library(db);
		var filter = this.ActiveFilter;
		var run = this.runId;
		var rows = await Task.Run(() => db.Query(0, new(Group: "RAW"), 0, -1, false).Rows);
		var editor = new RecipeEditor(this.draft, this.suggested, this.selected);
		var dialog = editor.Window;
		var reference = rows.FirstOrDefault(r => r.Id == this.selected?.Id) ?? rows.FirstOrDefault();
		if (reference is null)
		{
			if (sceneOnly)
				throw new InvalidOperationException("设置场景仅适用于 RAW 和 BIN 文件。");
			editor.Tabs.SelectedIndex = 4;
			if ((await editor.ShowAsync(this)).Recipe is { } settings)
			{
				this.draft = settings;
				await this.RefreshAsync(false);
				this.Message("已更新分析草稿。");
			}
			return;
		}
		var matching = rows.ToArray();
		if (run != 0 || filter.Narrowed)
		{
			var ids = await Task.Run(() => db.Query(run, filter, 0, -1, false).Rows.Select(r => r.Id).ToHashSet());
			matching = rows.Where(r => ids.Contains(r.Id)).ToArray();
		}
		var groups = new List<(string Name, ResultRow[] Items)>
		{
			("当前文件", [ reference ]),
			("已选", rows.Where(r => selectedIds.Contains(r.Id)).ToArray()),
			("当前筛选", matching),
			("同分辨率", rows.Where(r => r.Size == reference.Size).ToArray()),
			($"{reference.Extension} · {reference.Bytes:N0} B", rows.Where(r => r.Bytes == reference.Bytes && r.Extension == reference.Extension).ToArray()),
			("同目录", rows.Where(r => Path.GetDirectoryName(r.PathName) == Path.GetDirectoryName(reference.PathName)).ToArray()),
			("整个项目", rows.ToArray()),
		};
		foreach (var g in rows.Where(r => r.Width.HasValue).GroupBy(r => r.Size))
			groups.Add(($"分辨率 · {g.Key}", g.ToArray()));
		foreach (var g in rows.Where(r => r.Prediction is not null).GroupBy(r => r.Prediction))
			groups.Add(($"均值 · {g.Key}", g.ToArray()));
		foreach (var g in rows.GroupBy(r => r.Suggestion))
			groups.Add(("场景建议 · " + (string.IsNullOrEmpty(g.Key) ? "未知" : g.Key), g.ToArray()));
		foreach (var g in rows.GroupBy(r => (r.Bytes, r.Extension)).Where(g => g.Key != (reference.Bytes, reference.Extension)).OrderByDescending(g => g.Count()))
			groups.Add(($"{g.Key.Extension} · {g.Key.Bytes:N0} B", g.ToArray()));
		var defaultGroup = sceneOnly || this.picked.Count > 1 ? 1 : filter.Narrowed ? 2 : 4;
		var scope = Choice(groups.Select(g => $"{g.Name}   ({g.Items.Length})").ToArray(), defaultGroup);
		var mode = Choice([ "只设置解析模板", "只设置场景", "保存项目规则", "停用规则", "重新识别", "撤销最近一次分组设置" ], sceneOnly ? 1 : 0);
		var scene = Choice([ "Dark · 暗场", "Light · 亮场", "其他", "待确认", "采用各图均值" ], 4);
		var phase = Choice([ "待确认", "RGGB", "GRBG", "GBRG", "BGGR", "UNKNOWN" ]);
		var token = new TextBox { PlaceholderText = "例如 S5 Dark，多个完整词用空格分隔" };
		var auto = new CheckBox { Content = "以后匹配时自动分析", IsChecked = false };
		var rules = db.Rules();
		var rule = Choice(rules.Select(r => r.Token).ToArray());
		var options = new List<(string Name, Layout? Layout)>();
		if (this.draft.Input is { } draft)
			options.Add(("当前草稿 · " + draft.Format + $" {draft.Width}×{draft.Height}", draft));
		foreach (var saved in rules.Select(r => r.Plan.Input!).DistinctBy(l => l.Format + l.Width + ":" + l.Height + ":" + l.RowStrideBytes))
			options.Add(($"已存 · {saved.Format} {saved.Width}×{saved.Height} {saved.CfaAtFileOrigin}", saved));
		var layout = Choice([]);
		var target = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		scope.Width = 310;
		target.Children.Add(new TextBlock { Text = "目标分组", VerticalAlignment = VerticalAlignment.Center });
		target.Children.Add(scope);
		target.Children.Add(Hint("分组确认和解析模板共用此范围，仅作用于 RAW 和 BIN。"));
		dialog.Body.Children.Insert(1, target);
		var sceneField = Field("场景", scene, 190);
		var action = new WrapPanel { Children = { Field("操作", mode, 240), sceneField } };
		var template = new WrapPanel { Children = { Field("布局 · 自动候选仅供观察，必须确认文件原点相位", layout, 460), Field("CFA", phase, 145) } };
		var rulePanel = new WrapPanel { Children = { Field("文件名与路径关键词", token, 385), auto, Field("已保存规则", rule, 180) } };
		var previews = new StackPanel { Spacing = 6 };
		var note = Hint("");
		var summary = Hint("");
		var group = new StackPanel { Margin = new(3, 5), Spacing = 3, Children = { action, template, rulePanel, summary, note, previews } };
		var groupPage = new TabItem { Header = "文件分组", Content = new ScrollViewer { Content = group } };
		editor.Tabs.Items.Insert(0, groupPage);
		editor.Tabs.SelectedIndex = 0;
		var fill = new Button { Content = "填入解析页", VerticalAlignment = VerticalAlignment.Center, Margin = new(0,8,0,0) };
		template.Children.Add(fill);
		var baseCount = options.Count;
		var busy = false;
		var images = new List<FrameCanvas>();
		using var close = new CancellationTokenSource();
		var generation = 0;
		var chosen = Array.Empty<ResultRow>();
		Layout? Current() => layout.SelectedIndex >= 0 && options[layout.SelectedIndex].Layout is { } input
			? input with { CfaAtFileOrigin = phase.SelectedIndex > 0 ? phase.SelectedItem!.ToString()! : "" } : null;
		void DescribeSelection()
		{
			var m = mode.SelectedIndex;
			sceneField.IsVisible = m == 1;
			template.IsVisible = m == 0;
			scope.IsEnabled = m <= 1 || editor.Tabs.SelectedIndex != 0;
			rulePanel.IsVisible = m is 2 or 3;
			token.IsEnabled = auto.IsEnabled = m == 2;
			rule.IsEnabled = m == 3;
			chosen = groups[scope.SelectedIndex].Items;
			var plan = Current();
			if (m == 2)
			{
				plan = this.draft.Input;
				var match = new ImportRule(token.Text ?? "", this.draft);
				chosen = string.IsNullOrWhiteSpace(token.Text) ? [] : rows.Where(r => match.Matches(r.RelativePath)).ToArray();
			}
			var locked = chosen.Count(r => (m == 1 ? r.SceneSource : r.LayoutSource) == Catalog.Locked);
			var conflict = chosen.Count(r => r.Issue.Length > 0 || m != 1 && plan is not null && !plan.Fits(r.Bytes));
			summary.Text = $"目标 {chosen.Length}   手工锁定 {locked}   异常或长度不符 {conflict}   ·   批量设置跳过锁定项，旧测量与判定保留在原版本。";
			note.Text = m switch
			{
				0 => "每行一种候选，按首、中、末抽样。点击小图选布局。相位选 UNKNOWN 可灰度浏览，不做正式分析。",
				1 => "采用各图均值时，按每张图的预测分别保存 Dark 或 Light。手工锁定、清单、低置信和无均值项会跳过。",
				2 => "使用本窗口的解析、场景和检测参数保存项目规则。命中示例  " + string.Join("、", chosen.Take(3).Select(r => r.Name)),
				3 => "停用后不再对新文件自动套用，历史结果保留。",
				4 => "重新匹配当前项目的规则，不重写历史结果。",
				_ => "恢复上一次操作前同一源修订的布局、场景和锁定设置。",
			};
			previews.IsVisible = m == 0;
		}

		async Task SamplesAsync()
		{
			++generation;
			var version = generation;
			var ct = close.Token;
			foreach (var image in images)
				image.Clear();
			images.Clear();
			previews.Children.Clear();
			busy = true;
			fill.IsEnabled = false;
			layout.ItemsSource = null;
			options.RemoveRange(baseCount, options.Count - baseCount);
			phase.SelectedIndex = 0;
			var set = groups[scope.SelectedIndex].Items;
			var samples = set.Length == 0 ? [] : new[] { set[0], set[set.Length / 2], set[^1] }.DistinctBy(r => r.Id).ToArray();
			// Show the per-file choices of the whole group, with alternatives from each sampled file.
			var known = Library.ParseSizes(db.Preference("raw-sizes") ?? Library.DefaultSizes);
			var candidates = await Task.Run(() =>
			{
				var found = new List<Layout>();
				foreach (var row in set.Where(r => r.PreviewLayout is not null).DistinctBy(r => r.PreviewLayout))
					found.Add(row.PreviewRecipe(new Recipe()).Input!);
				foreach (var row in samples.Where(r => r.Issue.Length == 0))
				{
					using var stream = File.OpenRead(row.PathName);
					var detection = RawLayoutDetection.Detect(stream, row.PathName, ct, known, true);
					foreach (var candidate in detection?.Candidates ?? [])
					{
						if (candidate.AsLayout() is { } input)
							found.Add(input);
					}
				}
				return found.DistinctBy(x => (x.Width,x.Height,x.RowStrideBytes,x.Format,x.Bits,x.BigEndian,x.LeftAligned)).ToArray();
			}, ct);
			if (ct.IsCancellationRequested || version != generation)
				return;
			foreach (var input in candidates)
			{
				var order = input.Format == "RAW16" ? (input.BigEndian ? "BE" : "LE") + (input.LeftAligned ? " MSB" : " LSB") : "";
				options.Add(($"{input.Width}×{input.Height} · {input.Format} · {input.Bits} bit {order}", input));
			}
			layout.ItemsSource = options.Select(o => o.Name).ToArray();
			var preferred = options.FindIndex(o => o.Layout is { } input && set.Length > 0 && input.Fits(set[0].Bytes)
				&& (!set[0].Width.HasValue || (input.Width, input.Height, input.Bits) == (set[0].Width, set[0].Height, set[0].Bits)));
			layout.SelectedIndex = preferred >= 0 ? preferred : options.Count > 0 ? 0 : -1;
			if (layout.SelectedIndex >= 0 && layout.SelectedIndex < baseCount)
				phase.SelectedItem = options[layout.SelectedIndex].Layout!.CfaAtFileOrigin;
			fill.IsEnabled = layout.SelectedIndex >= 0;
			busy = false;
			DescribeSelection();
			foreach (var opt in options.Take(6).ToArray())
			{
				var input = opt.Layout!;
				var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
				previews.Children.Add(Hint(opt.Name + $"   ·   {input.RowStrideBytes} B/行   ·   {input.FrameCount} 帧"));
				previews.Children.Add(strip);
				foreach (var sample in samples)
				{
					if (!input.Fits(sample.Bytes) || sample.Issue.Length > 0)
					{
						strip.Children.Add(Hint("不兼容"));
						continue;
					}
					var data = await Task.Run(() =>
					{
						var frame = BatchEngine.Preview(sample, this.draft with { Input = input }, 0, ct);
						var step = Math.Max(1, Math.Max(frame.Width, frame.Height) / 320);
						return (frame.Width, frame.Height, step, pixels: PreviewPixels.Bgra(frame, step, -1, 1, false, ct));
					}, ct);
					if (ct.IsCancellationRequested || version != generation)
						return;
					var thumb = new FrameCanvas { Width = 225, Height = 94, HideMarks = true, IsHitTestVisible = false };
					var thumbnail = new global::Cis.Core.Frame((data.Width + data.step - 1) / data.step, (data.Height + data.step - 1) / data.step, 8, []);
					thumb.Display(thumbnail, data.pixels, 1, []);
					images.Add(thumb);
					var button = new Button { Content = thumb, Padding = new(2) };
					button.Click += (_, _) => layout.SelectedIndex = options.IndexOf(opt);
					ToolTip.SetTip(button, sample.RelativePath);
					strip.Children.Add(button);
				}
			}
		}

		async Task LoadAsync()
		{
			try { await SamplesAsync(); }
			catch (Exception ex)
			{
				busy = false;
				if (!close.IsCancellationRequested)
					dialog.Message.Text = ex.Message;
			}
		}
		fill.Click += (_, _) =>
		{
			if (!busy && Current() is { } layoutToEdit)
				editor.UseCandidate(layoutToEdit);
		};
		layout.SelectionChanged += (_, _) =>
		{
			if (busy)
				return;
			if (layout.SelectedIndex >= 0 && layout.SelectedIndex < baseCount)
				phase.SelectedItem = options[layout.SelectedIndex].Layout?.CfaAtFileOrigin;
			DescribeSelection();
		};
		token.TextChanged += (_, _) => DescribeSelection();
		mode.SelectionChanged += async (_, _) =>
		{
			DescribeSelection();
			if (mode.SelectedIndex == 0)
				await LoadAsync();
		};
		scope.SelectionChanged += async (_, _) =>
		{
			DescribeSelection();
			if (mode.SelectedIndex == 0)
				await LoadAsync();
		};
		dialog.Opened += async (_, _) =>
		{
			DescribeSelection();
			if (!sceneOnly)
				await LoadAsync();
		};
		var bind = dialog.Action("绑定解析到本组", () => editor.WithValidDraft(r => dialog.Close((r, true))));
		var apply = dialog.Action("应用分组", () =>
		{
			if (mode.SelectedIndex <= 1 && chosen.Length == 0)
				dialog.Message.Text = "请先选择包含 RAW 文件的分组。";
			else if (mode.SelectedIndex == 0 && (busy || Current() is null || phase.SelectedIndex <= 0))
				dialog.Message.Text = "请先选择布局和确认文件原点 CFA。";
			else
				editor.WithValidDraft(r => dialog.Close((r, true)));
		}, true);
		var generalActions = dialog.Actions.Children.Skip(1).Where(b => b != apply).ToArray();
		void UpdateActions()
		{
			var grouping = editor.Tabs.SelectedIndex == 0;
			foreach (var button in generalActions)
				button.IsVisible = !grouping;
			apply.IsVisible = grouping;
			bind.IsVisible = !grouping;
			bind.IsEnabled = groups[scope.SelectedIndex].Items.Length > 0;
			dialog.Message.Text = "";
			DescribeSelection();
		}
		scope.SelectionChanged += (_, _) => bind.IsEnabled = groups[scope.SelectedIndex].Items.Length > 0;
		editor.Tabs.SelectionChanged += (_, e) =>
		{
			if (e.Source == editor.Tabs)
				UpdateActions();
		};
		UpdateActions();
		dialog.Closed += (_, _) =>
		{
			close.Cancel();
			foreach (var image in images)
				image.Clear();
		};
		var (recipe, assign) = await editor.ShowAsync(this);
		if (recipe is null)
			return;
		if (!assign)
		{
			this.draft = recipe;
			await this.RefreshAsync(false);
			this.Message("草稿已更新，点击分析可生成新版本。");
			return;
		}
		var operation = editor.Tabs.SelectedIndex == 0 ? mode.SelectedIndex : -1;
		if (operation == -1)
		{
			chosen = groups[scope.SelectedIndex].Items;
			this.draft = recipe with { Input = this.draft.Input, Scene = this.draft.Scene };
		}
		else
			this.draft = recipe;
		if (operation <= 1)
		{
			var input = operation == -1 ? recipe.Input : operation == 0 ? Current() : null;
			var name = operation <= 0 ? null : new[] { "dark", "flat", "other", "unknown", "mean" }[scene.SelectedIndex];
			var update = await Task.Run(() => db.Confirm(chosen, input, name));
			if (operation <= 0)
				await this.BusyAsync(ct => { library.Recognize(ct); return Task.CompletedTask; });
			this.Message($"已应用 {update.Applied} 个文件，跳过 {update.Skipped} 个。");
		}
		else if (operation == 5)
		{
			db.UndoConfirmation();
			await this.BusyAsync(ct => { library.Recognize(ct); return Task.CompletedTask; });
		}
		else
		{
			if (operation == 2)
				db.SaveRule(new(token.Text!.Trim(), this.draft, auto.IsChecked == true));
			if (operation == 3 && rule.SelectedIndex >= 0)
				db.SaveRule(rules[rule.SelectedIndex], false);
			await this.BusyAsync(async ct =>
			{
				library.Recognize(ct, force: operation == 4);
				await library.AutoAnalyzeAsync(this.engine!, this.workers, null, ct);
			});
		}
		this.runId = this.compareId = 0;
		await this.LoadRunsAsync();
	}
}
