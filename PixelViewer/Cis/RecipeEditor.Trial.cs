using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using global::Cis.Batch;
using global::Cis.Codecs;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;
using Frame = global::Cis.Core.Frame;

namespace Carina.PixelViewer.Cis;

sealed partial class RecipeEditor
{
	static string Level(int[]? black) => black is null ? "待确认" : black.All(v=>v==black[0]) ? $"{black[0]} DN" : string.Join("/",black);

	Layout? LayoutFor(ResultRow row)
	{
		var key = (row.Template,row.Bytes);
		if (!this.knownLayouts.TryGetValue(key,out var input))
		{
			input = row.Resolve(this.saved).Input;
			this.knownLayouts.Add(key,input);
		}
		return input;
	}

	void UpdateTests()
	{
		var suite = this.editing.Tests!;
		var layout = this.dirtyLayout && this.Check("Simulate").IsChecked==true ? this.layout : this.Sample?.Resolve(this.saved).Input;
		var levels = this.targets.Where(r=>r.Raw).Select(this.LayoutFor).OfType<Layout>()
			.Select(l=>Level(l.BlackLevelDn)).Distinct().ToArray();
		var hint = "输入单值或 R,Gr,Gb,B 四值。0 表示不扣黑，清空不等于 0。";
		if (levels.Length>1)
			hint = "文件默认混合 · "+string.Join("、",levels.Take(4))+"    下表为当前样本。";
		var issues = new List<string>();
		foreach (var id in TestSuite.Ids)
		{
			var label = this.effective[id];
			var title = TestSuite.Titles[Array.IndexOf(TestSuite.Ids,id)];
			this.tabs[id].Content = title + (this.changed.Contains(id) ? " *" : "");
			if (suite[id].Mode == "judge" && !suite[id].Limits.Enabled)
				issues.Add($"{title} · 请填写判退限值，或切到只统计。");
			if (id=="cluster")
			{
				label.Text = suite.Cluster.Input=="points" ? "原始点 P" : "剔线后 Q";
				continue;
			}
			var item = suite.Effective(id);
			var source = item.CandidateSource=="points" && id=="badLine" ? "沿用点" : item.Black.Dn is null ? "跟随" : "独立";
			var levelsForSample = item.Black.Dn ?? layout?.BlackLevelDn;
			label.Text = $"{source} · {(levelsForSample?.Distinct().Count() > 1 ? "四通道 " : "")}{Level(levelsForSample)}";
			ToolTip.SetTip(label, label.Text);
			this.inputs["tests."+id+".black"].ClearValue(TextBox.BorderBrushProperty);
			if (item.Mode=="off" || item.Black.Dn is null)
				continue;
			var maximum = item.Black.Dn.Max();
			var invalid = this.rows.Where(r=>r.Raw && this.LayoutFor(r) is { } sourceLayout && maximum>=sourceLayout.WhiteLevelDn).ToArray();
			if (invalid.Length>0)
			{
				this.inputs["tests."+id+".black"].SetValue(TextBox.BorderBrushProperty,Brushes.IndianRed);
				issues.AddRange(invalid.Select(r=>$"{r.RelativePath} · {id} 黑电平 {maximum} ≥ 白电平 {this.LayoutFor(r)!.WhiteLevelDn}"));
			}
		}
		this.breakdown = string.Join("\n",issues);
		if (issues.Count>0)
			this.invalid = issues.Count == 1 ? issues[0] : $"{issues.Count} 项参数需核对，请查看明细。";
		var before = this.saved.Tests!.Keys(this.saved with { Input=layout,Scene="flat" });
		var after = suite.Keys(this.editing with {Input=layout,Scene="flat"});
		var affected = TestSuite.Ids.Where(id=>before[id]!=after[id]).Select(id=>TestSuite.Titles[Array.IndexOf(TestSuite.Ids,id)]).ToArray();
		if (affected.Length>0)
			hint = "亮场将重测   "+string.Join("、",affected)+(before["Q"] != after["Q"] ? "   ·   剔线后坏点 Q 更新" : "");
		else if (this.changed.Count>0)
			hint = "RAW 测量条件未变。只改限值可仅重判。";
		this.Text("TestHint").Text = hint;
	}

	async Task TrialAsync(bool debounce)
	{
		this.pending?.Cancel();
		this.pending = new();
		var ct = this.pending.Token;
		var request = ++this.generation;
		var sample = this.Sample;
		var canvas = this.Get<FrameCanvas>("TrialCanvas");
		var test = this.testTask;
		var index = this.FrameIndex;
		var simulate = test && this.dirtyLayout && this.Check("Simulate").IsChecked == true;
		if (this.invalid.Length>0)
			return;
		if (sample is null || sample.Issue.Length>0)
		{
			canvas.Clear();
			this.Text("TrialTitle").Text = "无可用样本";
			this.Text("TrialValue").Text = sample?.Issue ?? "请选择包含文件的范围";
			foreach (var block in this.values.Values)
				block.Text = "—";
			return;
		}
		var mean = this.Check("UseMean").IsChecked == true;
		var plan = sample.ForRun(test ? this.editing : this.saved,mean);
		var temporary = simulate || !test && this.action is FileAction.Layout or FileAction.Default
			&& (this.dirtyLayout || this.baseline is null);
		if (temporary && sample.Raw)
			plan = plan with { Input = this.layout };
		var previewOnly = sample.Raw && (plan.Input is null || plan.Input.CfaAtFileOrigin=="UNKNOWN");
		if (previewOnly && plan.Input is null)
			plan = sample.PreviewRecipe(plan);
		var previewTitle = temporary ? "候选预览 · 未应用" : sample.Raw ? "已生效 · 解析预览" : "图像预览";
		this.Text("TrialTitle").Text = test ? "上次试算 · 正在更新" : previewTitle;
		var scene = plan.Scene switch { "flat"=>"亮场", "dark"=>"暗场", _=>"未确认" };
		this.Text("Source").Text = $"帧 {index+1}   ·   {(simulate ? "模拟新解析" : temporary || previewOnly ? "候选预览" : sample.Template is not null ? sample.LayoutSource : sample.Raw ? "项目默认" : sample.Type)}   ·   {scene}\n"
			+ (sample.Raw && plan.Input is not null ? LayoutLabel(plan.Input) : sample.Name);
		try
		{
			if (debounce)
				await Task.Delay(300,ct);
			var output = await Task.Run(() =>
			{
				var frame = BatchEngine.Preview(sample, plan, index, ct);
				var result = test && !previewOnly ? Analyzer.Analyze(frame,plan,ct) : null;
				var step = Math.Max(1,Math.Max(frame.DisplayWidth,frame.DisplayHeight)/640);
				var pixels = PreviewPixels.Bgra(frame,step,-1,1,true,ct);
				return (frame, result, pixels, step);
			},ct);
			if (ct.IsCancellationRequested || request!=this.generation)
				return;
			var regions = output.result?.Regions.Where(r=>r.Name is "Center" or "TL" or "TR" or "BL" or "BR")
				.Select(r=>new Defect("roi",r.Rect.X,r.Rect.Y,r.Rect.Width,r.Rect.Height,0,Reason:r.Name)).ToArray() ?? [];
			var oldPoint = (canvas.X,canvas.Y);
			var same = canvas.Data?.Width == output.frame.Width && canvas.Data?.Height == output.frame.Height;
			canvas.Layers = [ "ROI","编号" ];
			canvas.HideMarks = false;
			canvas.Display(output.frame,output.pixels,output.step,regions,same);
			canvas.Locate(same ? oldPoint.X : output.frame.Width/2,same ? oldPoint.Y : output.frame.Height/2);
			var m = output.result?.Metrics;
			if (m is null)
			{
				foreach (var value in this.values.Values)
					value.Text = "—";
				this.Text("TrialTitle").Text = previewOnly ? "仅预览 · 请确认解析与 CFA" : previewTitle;
				this.calculation = this.Text("TrialValue").Text = $"{sample.Name}\n{sample.Bytes:N0} B   ·   {sample.SceneGroup}\n{sample.Evidence}";
			}
			else
			{
				var verdict = m.JudgePlan(plan);
				this.Text("TrialTitle").Text = $"{(simulate ? "模拟新解析" : "当前帧试算")}   ·   {verdict.Status}";
				this.calculation = AnalysisWindow.Describe(output.result!,plan,verdict.Reason);
				foreach (var id in TestSuite.Ids)
				{
					var v = sample.Raw ? m.ItemVerdict(plan,id) : verdict;
					var text = id switch
					{
						"badPixel" => $"{m.Bad} 点", "badLine" => $"{m.Rows} 行 / {m.Columns} 列",
						"cluster" => $"{m.Clusters} 簇", "ratio" => $"RG {m.Rg:F6}",
						"colorShading" => $"TL {m.Corners.FirstOrDefault()?.Rg:F6}", _ => $"μ {m.Mean:F2}",
					};
					this.values[id].Text = v.Status is "关闭" or "不适用" ? v.Status : text+"  "+v.Status;
					this.values[id].Foreground = Brush.Parse(v.Status is "FAIL" or "无效" ? "#B63D32" : "#155396");
					ToolTip.SetTip(this.values[id],v.Reason.Length>0 ? v.Reason : text);
				}
				var result = $"Ratio   R/G {m.Rg:F6}    B/G {m.Bg:F6}\n";
				var center = output.result!.Regions.FirstOrDefault(r=>r.Name=="Center");
				result += $"中心     R/G {center?.Rg:F6}    B/G {center?.Bg:F6}\n";
				result += "各角 ÷ 中心      CS_RG          CS_BG\n";
				foreach (var c in m.Corners)
					result += $"{c.Name}                  {c.Rg?.ToString("F6") ?? "—"}          {c.Bg?.ToString("F6") ?? "—"}\n";
				if (!m.Raw)
					result = $"普通图像 · 均值 {m.Mean:F4}    SDV {m.Sdv:F4}";
				this.Text("TrialValue").Text = result.TrimEnd();
				if (test && !debounce)
					this.Feedback($"第 {index+1} 帧试算完成 · 未保存，未启动批次。{verdict.Reason}",verdict.Status is "无效" or "FAIL");
			}
			this.Text("CompactResult").Text = m is null ? this.Text("TrialTitle").Text+"   "+sample.Name :
				$"第 {index+1} 帧   ·   {this.Text("TrialTitle").Text}     Ratio   R/G {m.Rg:F6}   B/G {m.Bg:F6}\n各角 ÷ 中心   "+
				string.Join("    ",m.Corners.Select(c=>$"{c.Name} {c.Rg:F6} / {c.Bg:F6}"));
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
		catch (Exception ex)
		{
			if (!ct.IsCancellationRequested && request == this.generation)
			{
				canvas.Clear();
				this.Text("TrialTitle").Text = "当前帧不可用";
				this.Text("TrialValue").Text = ex.Message;
				this.Text("CompactResult").Text = ex.Message;
				foreach (var value in this.values.Values)
					value.Text = "—";
			}
		}
	}
}
