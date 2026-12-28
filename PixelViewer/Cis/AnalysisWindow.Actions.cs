using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using global::Cis.Batch;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	async Task EditRecipeAsync()
	{
		var scope = this.Get<ComboBox>("Scope").SelectedItem!.ToString()!;
		var editor = new RecipeEditor(this.draft, this.suggested, this.selected, scope);
		var (recipe, assign) = await editor.ShowAsync(this);
		if (recipe is null)
			return;
		if (assign)
		{
			var rows = await this.ScopeAsync(false);
			var ids = rows.Where(r => r.Raw).ToArray();
			var update = await Task.Run(() => this.catalog!.Confirm(ids, recipe.Input, null));
			this.draft = recipe with { Input = this.draft.Input, Scene = this.draft.Scene };
			this.Message($"已更新 {update.Applied} 张 RAW 的布局，跳过 {update.Skipped} 张，场景和规格独立设置。");
		}
		else
		{
			this.draft = recipe;
			this.Message("草稿已更新，点击“开始分析”发布新版本。");
		}
		if (assign)
			await this.BusyAsync(ct => { new Library(this.catalog!).Recognize(ct); return Task.CompletedTask; });
		await this.RefreshAsync(false);
	}

	async Task ExportAsync()
	{
		var rows = await this.ScopeAsync(true);
		var dialog = new DeskDialog("导出当前版本", 570, 365);
		var excelMode = new CheckBox { Content = "Excel 模式 · UTF-8 BOM，保护文本字段", IsChecked = this.excel };
		var labels = new CheckBox { Content = "输出原始文件坐标标注图，需要读取原图", IsChecked = this.overlays };
		if (this.runId != 0)
			dialog.Body.Children.Add(Hint($"版本 #{this.runId}  ·  {rows.Count} 个文件  ·  未完成或无效 {rows.Count(r => r.State is not ("PASS" or "FAIL" or "仅统计"))} 个。\n结果将保存到项目下的 exports 独立目录。"));
		dialog.Body.Children.Add(excelMode);
		if (this.runId != 0)
			dialog.Body.Children.Add(labels);
		else
			dialog.Body.Children.Add(Hint($"导出 {rows.Count} 行 recognition.csv，包含全图均值、分界、饱和率及识别依据，不包含判退结论。"));
		dialog.Action("导出", () => dialog.Close(true), true);
		if (!await dialog.ShowDialog<bool>(this))
			return;
		this.excel = excelMode.IsChecked == true;
		this.overlays = this.runId != 0 && labels.IsChecked == true;
		var filter = this.ActiveFilter;
		var id = this.runId;
		var dir = "";
		this.Message("正在写入结果和参数快照…");
		await this.BusyAsync(token =>
		{
			dir = Exporter.Export(this.catalog!, id, filter, rows, this.overlays, this.excel, token);
			return Task.CompletedTask;
		});
		this.Message($"导出完成   {dir}");
		var done = new DeskDialog("已保存分析结果", 660, 255);
		done.Body.Children.Add(new TextBox { Text = dir, IsReadOnly = true });
		done.Action("打开目录", () =>
		{
			Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
			done.Close();
		}, true);
		await done.ShowDialog(this);
	}

	Filter CaptureFilter() => this.ActiveFilter with
	{
		Visible = this.grid.Columns.Where(c => c.IsVisible).Select(c => (string)c.Tag!).ToArray(),
		Widths = this.grid.Columns.ToDictionary(c => (string)c.Tag!, c => Math.Max(70, c.ActualWidth)),
	};

	async Task FiltersAsync()
	{
		var dialog = new DeskDialog("筛选、排序与可见列", 762, 660);
		var views = this.catalog!.Views();
		var names = views.Keys.ToArray();
		var saved = Choice([ "选择保存的筛选", ..names ]);
		var preset = Choice([ "保持当前列", "混合目录", "点线簇", "色比", "A/B 对比", "重置布局" ]);
		dialog.Body.Children.Add(Field("列视图", preset, 330));
		var name = new TextBox { PlaceholderText = "填写名称可保存筛选" };
		var a = this.ActiveFilter;
		var fields = this.grid.Columns.Where(c => c.Tag is string { Length: > 0 }).DistinctBy(c => c.Tag).ToArray();
		var keys = fields.Select(c => (string)c.Tag!).ToArray();
		var captions = keys.Select(key => this.captions[key]).ToArray();
		var ops = new[] { "", ">", ">=", "=", "<=", "<", "<>", "为空", "有值" };
		var field = Choice(captions, Array.IndexOf(keys, a.Field == "Bad" ? "RawBad" : a.Field));
		var field2 = Choice(captions, Array.IndexOf(keys, a.Field2 == "Bad" ? "RawBad" : a.Field2));
		var op = Choice(ops, Array.IndexOf(ops, a.Operator));
		var op2 = Choice(ops, Array.IndexOf(ops, a.Operator2));
		var v1 = new TextBox { Text = a.Value.ToString(CultureInfo.InvariantCulture) };
		var v2 = new TextBox { Text = a.Value2.ToString(CultureInfo.InvariantCulture) };
		var join = Choice([ "并且", "或者" ], a.Either ? 1 : 0);
		var selection = new WrapPanel
		{
			Children =
			{
				Field("已有筛选", saved, 330), Field("保存名称", name, 330),
				Field("数值列 1", field, 190), Field("条件", op, 115), Field("值", v1, 145), Field("组合", join, 145),
				Field("数值列 2", field2, 190), Field("条件", op2, 115), Field("值", v2, 145),
			},
		};
		dialog.Body.Children.Add(selection);
		dialog.Body.Children.Add(Hint("单击表头按整批排序，前一次排序保留为次序。双条件可设置区间，饱和占比按 0 到 1 输入。"));
		var columns = new WrapPanel();
		foreach (var c in this.grid.Columns.Skip(1))
		{
			var check = new CheckBox { Content = this.captions[(string)c.Tag!], IsChecked = c.IsVisible, Width = 111, Tag = c };
			columns.Children.Add(check);
		}
		dialog.Body.Children.Add(columns);
		dialog.Action("清除筛选", () => dialog.Close(2));
		dialog.Action("应用", () => dialog.Close(1), true);
		var result = await dialog.ShowDialog<int>(this);
		if (result == 0)
			return;
		if (result == 2)
			this.ResetFilter();
		else
		{
			foreach (var check in columns.Children.OfType<CheckBox>())
				((DataGridColumn)check.Tag!).IsVisible = check.IsChecked == true;
			if (preset.SelectedIndex > 0)
			{
				foreach (var column in this.grid.Columns)
				{
					var key = (string)column.Tag!;
					column.IsVisible = key is "FileName" or "Resolution" or "SceneGroup" or "Extension" or "Rg" or "Status" ||
						preset.SelectedIndex switch
						{
							1 => key is "ScanMean" or "ScanSaturation" or "CutDn" or "Confidence" or "Type" or "LayoutState" or "RawBad" or "RawRows" or "RawColumns" or "ImageBad" or "DetectedFormat",
							2 => key is "RawBad" or "Isolated" or "RawRows" or "RawColumns" or "Clusters" or "MaxArea" or "Lines" or "Longest",
							3 => key is "Bg" or "GrGb" or "Mean" or "Sdv" or "Saturation",
							4 => key is "Compared" or "DeltaBad" or "DeltaLines" or "DeltaClusters" or "Previous" or "RawBad",
							_ => true,
						};
				}
			}
			if (saved.SelectedIndex > 0)
			{
				this.filter = views[names[saved.SelectedIndex - 1]];
				if (this.filter.Visible is { } visible)
				{
					foreach (var column in this.grid.Columns)
					{
						var key = (string)column.Tag!;
						column.IsVisible = visible.Contains(key);
						if (this.filter.Widths?.TryGetValue(key, out var width) == true)
							column.Width = new(width);
					}
				}
				this.binding = true;
				this.Get<TextBox>("Search").Text = this.filter.Text;
				this.Get<TextBox>("Site").Text = this.filter.Site;
				this.Get<ComboBox>("Group").SelectedItem = this.filter.Group;
				this.binding = false;
			}
			else
			{
				this.filter = a with
				{
					Field = keys[Math.Max(0,field.SelectedIndex)], Field2 = keys[Math.Max(0,field2.SelectedIndex)],
					Operator = ops[op.SelectedIndex], Operator2 = ops[op2.SelectedIndex],
					Value = double.Parse(v1.Text ?? "0", CultureInfo.InvariantCulture),
					Value2 = double.Parse(v2.Text ?? "0", CultureInfo.InvariantCulture),
					Either = join.SelectedIndex == 1,
				};
			}
			if (!string.IsNullOrWhiteSpace(name.Text))
				this.catalog.SaveView(name.Text, this.CaptureFilter());
		}
		await this.RefreshAsync(true);
	}

	async Task<List<ResultRow>> ScopeAsync(bool history)
	{
		var scope = this.Get<ComboBox>("Scope").SelectedIndex;
		var db = this.catalog!;
		var id = this.runId;
		var active = this.ActiveFilter;
		var local = this.picked.ToHashSet();
		var pageRows = this.current;
		var result = await Task.Run(() =>
		{
			var rows = scope switch
			{
				1 => db.Query(id, active, 0, -1, false).Rows,
				2 => db.Query(id, active, 0, -1, false).Rows.Where(r => local.Contains(r.Id)).ToList(),
				3 => db.Query(id, new(Group: "已标注"), 0, -1, false).Rows,
				4 => pageRows,
				_ => db.Query(history ? id : 0, new(Compare: history ? active.Compare : 0), 0, -1, false).Rows,
			};
			if (history || id == 0 || scope == 0)
				return rows;
			var ids = rows.Select(r => r.Id).ToHashSet();
			return db.Query(0, new(), 0, -1, false).Rows.Where(r => ids.Contains(r.Id)).ToList();
		});
		if (result.Count == 0)
			throw new InvalidOperationException("当前范围没有文件");
		return result;
	}

	async Task StartAsync(string action)
	{
		var db = this.catalog!;
		var engine = this.engine!;
		var parent = this.runId;
		var recipe = this.draft;
		var resume = action == "Resume";
		var judge = action == "Judge";
		var rows = resume ? await Task.Run(() => db.Query(parent, new(), 0, -1, false).Rows) : await this.ScopeAsync(judge);
		if (judge)
			rows.RemoveAll(r => r.Plan is null);
		if (rows.Count == 0)
			throw new InvalidOperationException("选定的范围中没有该版本的记录。");
		var missing = rows.Count(r => r.Raw && r.Template is null && recipe.Input is null);
		var bytes = rows.Sum(r => r.Bytes);
		var raw = rows.Count(r => r.Raw);
		var assigned = rows.Count(r => r.Template is not null);
		var prior = this.runs.FirstOrDefault(r => r.Id == parent);
		var dialog = new DeskDialog(resume ? "恢复未完成项" : judge ? "仅按新规格重判" : "确认本次分析", 690, 480);
		dialog.Body.Children.Add(Hint($"固定范围   {rows.Count:N0} 个文件    RAW {raw:N0}   普通图像 {rows.Count - raw:N0}\n已绑定模板 {assigned}   待确认 {missing}   {(judge ? "原图读取 0 B" : $"源数据 {bytes / 1048576d:F2} MiB")}"));
		if (!resume)
		{
			var old = prior is null ? new Recipe() : Recipe.Parse(prior.Json);
			var change = recipe.MeasurementKey(true) != old.MeasurementKey(true) || recipe.MeasurementKey(false) != old.MeasurementKey(false);
			if (!judge)
			{
				var cached = await Task.Run(() => db.EstimateReuse(rows, recipe));
				dialog.Body.Children.Add(Hint($"预计可复用首帧 {cached} 个文件，运行时仍校验内容摘要。"));
			}
			var oldLimits = System.Text.Json.JsonSerializer.SerializeToNode(old.Limits, Recipe.Json)!.AsObject();
			var newLimits = System.Text.Json.JsonSerializer.SerializeToNode(recipe.Limits, Recipe.Json)!.AsObject();
			var changes = newLimits.Where(p => p.Value?.ToString() != oldLimits[p.Key]?.ToString())
				.Select(p => $"{p.Key}   {oldLimits[p.Key]?.ToString() ?? "关闭"} → {p.Value?.ToString() ?? "关闭"}").ToArray();
			if (changes.Length > 0)
				dialog.Body.Children.Add(Hint(string.Join("    ", changes)));
			dialog.Body.Children.Add(Hint($"草稿   {recipe.RecipeId}    场景 {recipe.Scene}    {(judge ? "沿用原测量" : change ? "按新测量条件计算" : "校验内容后复用相同测量")}\n亮差 {old.Detection.BrightDn} → {recipe.Detection.BrightDn} DN    暗差 {old.Detection.DarkDn} → {recipe.Detection.DarkDn} DN    覆盖率 {old.Detection.Line.MinCoverage:P1} → {recipe.Detection.Line.MinCoverage:P1}"));
			dialog.Body.Children.Add(Hint(recipe.Limits.Enabled ? "RAW 判退已启用，请确认门槛与使用场景。演示数值不代表生产规格。" : "RAW 未设置判退限值，只输出统计。"));
			if (judge && change)
				throw new InvalidOperationException("草稿改变了测量条件。请使用“开始分析”，或切回原版本只改规格。");
		}
		var eligible = !resume && !judge ? rows.Count(r => r.MeanScene(recipe) is not null) : 0;
		var means = new CheckBox
		{
			Content = $"本次按均值分场 · {eligible} 张布局匹配且未锁定的 RAW，其余沿用原设置",
			IsChecked = eligible > 0 && recipe.Scene == "unknown" && !recipe.Limits.Enabled && !recipe.Detection.RelativeEnabled,
		};
		if (eligible > 0)
			dialog.Body.Children.Add(means);
		if (missing > 0 && !resume && !judge)
			dialog.Body.Children.Add(Hint("自动预览未绑定正式模板，需在“分组确认”中核对布局和 CFA。仅查看亮暗场时可直接导出文件索引。"));
		var force = new CheckBox { Content = "强制重算 · 不复用历史测量", IsChecked = false };
		if (!judge && !resume)
			dialog.Body.Children.Add(force);
		var parallel = Choice([ "1", "2", "4", "8" ], Array.IndexOf(new[] { 1, 2, 4, 8 }, this.workers));
		if (!judge)
			dialog.Body.Children.Add(Field("并行文件数", parallel));
		dialog.Action("确认运行", () => dialog.Close(true), true);
		if (!await dialog.ShowDialog<bool>(this))
			return;
		this.workers = int.Parse(parallel.SelectedItem!.ToString()!);
		var workers = this.workers;
		var recalculate = force.IsChecked == true;
		var useMeans = means.IsChecked == true;
		var watch = Stopwatch.StartNew();
		var id = parent;
		long lastUpdate = 0;
		void Report(BatchProgress p)
		{
			var time = watch.ElapsedMilliseconds;
			if (p.Finished != p.Total && time - Interlocked.Read(ref lastUpdate) < 200)
				return;
			Interlocked.Exchange(ref lastUpdate, time);
			Dispatcher.UIThread.Post(() =>
			{
				var bar = this.Get<ProgressBar>("Progress");
				bar.IsIndeterminate = false;
				bar.Value = p.Finished * 100d / p.Total;
				this.Message($"#{p.RunId}   {p.Finished}/{p.Total}   复用 {p.Reused} 帧   异常 {p.Failed}   {p.File}");
			});
		}
		this.Message("正在冻结方案和文件清单…");
		await this.BusyAsync(async token =>
		{
			if (judge)
				id = engine.Rejudge(parent, recipe, rows, token);
			else
			{
				if (!resume)
					id = db.Begin(recipe, rows, parent, useMeans);
				await engine.RunAsync(id, workers, Report, token, recalculate);
			}
		});
		this.runId = id;
		this.compareId = resume ? prior?.Parent ?? 0 : parent;
		await this.LoadRunsAsync();
		this.Message($"#{id} 完成   {watch.Elapsed.TotalSeconds:F2} s   读取原图 {engine.Opened} 次   复用 {engine.Reused} 帧   候选重算 {engine.Reclassified} 帧");
	}

	async Task ToolsAsync()
	{
		var db = this.catalog!;
		var roots = db.Roots();
		var dialog = new DeskDialog("项目工具", 680, 395);
		var root = Choice(roots.Select(r => r.Path).ToArray());
		var action = Choice([ "导入元数据清单 CSV", "重新定位根目录", "一致性备份项目", "打开项目目录", "打开导出目录", "新建演示项目", "仅补算缺失 R/G · 使用已存通道均值", "将当前文件所在目录加入项目" ]);
		dialog.Body.Children.Add(Field("操作", action, 565));
		dialog.Body.Children.Add(Field("根目录 · 用于清单和重定位", root, 565));
		dialog.Body.Children.Add(Hint("清单按 relative_path 匹配，可含 lot、wafer、die_x、die_y、site、scene、sample_id 等列。重定位只恢复已核对内容摘要的文件。"));
		dialog.Action("继续", () => dialog.Close(true), true);
		if (!await dialog.ShowDialog<bool>(this))
			return;
		if (action.SelectedIndex < 2 && root.SelectedIndex < 0)
			throw new InvalidDataException("请先添加目录或文件");
		switch (action.SelectedIndex)
		{
			case 0:
				var files = await this.StorageProvider.OpenFilePickerAsync(new() { AllowMultiple = false,
					FileTypeFilter = [ new("CSV") { Patterns = [ "*.csv" ] } ] });
				if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
				{
					var rootId = roots[root.SelectedIndex].Id;
					var n = await Task.Run(() => new Library(db).ImportManifest(path, rootId));
					this.Message($"已匹配 {n} 条记录，更新后的元数据用于新版本。");
				}
				break;
			case 1:
				var folder = await this.PickFolderAsync("选择移动后的目录");
				if (folder is null)
					return;
				var source = roots[root.SelectedIndex].Id;
				var matched = 0;
				await this.BusyAsync(ct =>
				{
					matched = new Library(db).Relocate(source, folder, ct);
					return Task.CompletedTask;
				});
				this.Message($"已核实 {matched} 个文件，其余请增量扫描后重新分析。");
				break;
			case 2:
				await Task.Run(db.Backup);
				this.Message("已在项目 backups 目录创建一致性备份。");
				break;
			case 3: case 4:
				var dir = action.SelectedIndex == 3 ? db.Folder : Directory.CreateDirectory(Path.Combine(db.Folder, "exports")).FullName;
				Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
				return;
			case 5: await this.RunDemoAsync(); return;
			case 6:
				if (this.runId == 0)
					throw new InvalidOperationException("请先选择已完成的结果版本。");
				var ids = (await this.ScopeAsync(true)).Select(r => r.Id).ToHashSet();
				var id = this.runId;
				var updated = await Task.Run(() => db.RestoreRatios(id, ids, CancellationToken.None));
				this.Message($"已补算 {updated} 条，缺少通道或参考不足的记录保持空值。原图读取 0 次。");
				break;
			case 7:
				if (this.selected is { } item)
					await this.ImportAsync([ Path.GetDirectoryName(item.PathName)! ]);
				return;
		}
		await this.RefreshAsync(false);
	}
}
