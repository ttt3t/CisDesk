using Avalonia.Controls;
using Avalonia.Threading;
using global::Cis.Batch;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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

	internal async Task EditPlanAsync(string task = "layout")
	{
		if (this.catalog is not { } db || this.operation is not null)
			return;
		var filter = this.ActiveFilter;
		var run = this.runId;
		var selection = this.picked.ToHashSet();
		var current = this.selected;
		var frame = this.frameIndex;
		var fromFilter = filter.Narrowed && this.Get<ComboBox>("Scope").SelectedIndex == 1;
		var project = await Task.Run(() => db.Query(0, new(), 0, -1, false).Rows);
		var hits = await Task.Run(() => db.Query(run, filter, 0, -1, false).Rows.Select(r => r.Id).ToHashSet());
		var editor = new RecipeEditor(db,project,current,frame,selection,hits,fromFilter,task);
		await editor.ShowDialog(this);
		this.draft = db.CurrentPlan();
		if (editor.PublishedRun > 0)
		{
			this.runId = editor.PublishedRun;
			this.compareId = 0;
			await this.LoadRunsAsync();
			return;
		}
		if (run != 0)
		{
			this.UpdateCurrentPlan();
			return;
		}
		var position = (this.canvas.X, this.canvas.Y);
		await this.RefreshAsync(false);
		if (this.grid.SelectedItem is ResultRow row && current?.Id == row.Id)
		{
			var layout = row.PreviewRecipe(this.draft).Input;
			var validFrame = row.Raw && layout?.Fits(row.Bytes)==true && frame<layout.ResolveFrames(row.Bytes);
			await this.PreviewAsync(row, validFrame ? frame : 0);
			this.canvas.Locate(position.X,position.Y);
		}
	}
}
