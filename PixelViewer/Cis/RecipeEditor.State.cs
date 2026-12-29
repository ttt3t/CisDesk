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
	static JsonObject TestModel(Recipe plan)
	{
		var root = JsonNode.Parse(plan.Serialize())!.AsObject();
		var d = root["tests"]!["badLine"]!["detection"]!;
		if (d["column"] is null)
			d["column"] = d["line"]!.DeepClone();
		return root;
	}

	void LoadTests(Recipe recipe)
	{
		this.editing = recipe.Upgrade();
		this.syncing = true;
		this.Get<TextBox>("PlanName").Text = this.editing.RecipeId;
		this.Populate(TestModel(this.editing),false);
	}

	Recipe ReadTests()
	{
		var model = TestModel(this.editing);
		this.ApplyFields(model,false);
		model["recipeId"] = this.Get<TextBox>("PlanName").Text?.Trim();
		var result = Recipe.Parse(model.ToJsonString());
		return result with { Input = this.saved.Input, Scene = this.saved.Scene };
	}

	void SelectTest(string id)
	{
		this.currentTest = id;
		foreach (var (name, panel) in this.pages)
			panel.IsVisible = name == id;
		foreach (var (name,tab) in this.tabs)
			tab.Classes.Set("active",name==id);
		var title = id == "image" ? "JPEG / PNG" : TestSuite.Titles[Array.IndexOf(TestSuite.Ids,id)];
		this.Text("ItemTitle").Text = title + (id == "colorShading" ? "   ·   各角 ÷ 中心" : id == "cluster" ? "   ·   内部使用坏点候选" : "   ·   参数与限值");
		this.Button("Channels").IsVisible = this.Button("CopyBlack").IsVisible = id is not ("image" or "cluster");
		this.Button("Images").Classes.Set("active",id=="image");
		if (this.IsLoaded)
			this.Refresh();
	}

	void SyncGroups(int index)
	{
		this.syncing = true;
		var now = this.rows.FirstOrDefault(r=>r.Id == this.origin?.Id);
		this.groups.Clear();
		this.groups.Add(("当前文件", now is null ? [] : [now]));
		this.groups.Add(("明确选中",this.rows.Where(r=>this.picked.Contains(r.Id)).ToArray()));
		this.groups.Add(("全部筛选命中",this.rows.Where(r=>this.hits.Contains(r.Id)).ToArray()));
		this.groups.Add(("同分辨率",this.rows.Where(r=>now?.Width is not null && r.Size == now.Size).ToArray()));
		this.groups.Add(("同目录",this.rows.Where(r=>now is not null && Path.GetDirectoryName(r.PathName)==Path.GetDirectoryName(now.PathName)).ToArray()));
		this.groups.Add(("同后缀与字节数",this.rows.Where(r=>r.Bytes==now?.Bytes && r.Extension==now.Extension).ToArray()));
		this.groups.Add(("整个项目",this.rows.ToArray()));
		foreach (var set in this.rows.Where(r=>r.Raw).GroupBy(r=>(r.Extension,r.Bytes)))
			this.groups.Add(($"{set.Key.Extension} · {set.Key.Bytes:N0} B",set.ToArray()));
		foreach (var set in this.rows.Where(r=>r.Raw && r.Width is not null).GroupBy(r=>r.Size))
			this.groups.Add((set.Key,set.ToArray()));
		foreach (var set in this.rows.Where(r=>r.Prediction is not null).GroupBy(r=>r.Prediction))
			this.groups.Add(("均值 · "+set.Key,set.ToArray()));
		this.Box("ScopeChoice").ItemsSource = this.groups.Select(g=>$"{g.Title}  ({g.Items.Length})").ToArray();
		this.Box("ScopeChoice").SelectedIndex = Math.Clamp(index,0,this.groups.Count-1);
		this.syncing = false;
		this.SetScope();
	}

	void SetScope()
	{
		this.syncing = true;
		this.targets = this.groups[this.Box("ScopeChoice").SelectedIndex].Items;
		var rawOnly = !this.testTask && this.targets.Any(v=>v.Raw);
		var set = rawOnly ? this.targets.Where(r=>r.Raw).ToArray() : this.targets;
		this.samples = set.Length==0 ? [] : new[] {set.FirstOrDefault(r=>r.Id==this.origin?.Id),
			set.FirstOrDefault(r=>r.Issue.Length==0),set[set.Length/2],set[^1],
			set.FirstOrDefault(r=>r.Issue.Length>0 || r.Confidence=="低")}.OfType<ResultRow>().DistinctBy(r=>r.Id).ToArray();
		this.Box("Sample").ItemsSource = this.samples.Select(v=>(v.Id==this.origin?.Id ? "当前" : v.Issue!="" ? "异常" : v.Id==set.Last().Id ? "末张" : v.Id==set[set.Length/2].Id ? "中间" : "首张")+" · "+v.Name).ToArray();
		this.Box("Sample").SelectedIndex = this.samples.Length==0 ? -1 : 0;
		this.syncing = false;
		this.SetSample();
	}

	static string LayoutLabel(Layout input) => $"{input.Width}×{input.Height}  ·  {input.Format}  {input.Bits} bit  ·  {input.CfaAtFileOrigin}  ·  {input.RowStrideBytes} B/行";

	void SetSample()
	{
		var sample = this.Sample;
		this.candidates.Clear();
		this.baseline = sample is {Raw:true} ? sample.Resolve(this.saved).Input : null;
		if (sample is {Raw:true, PreviewLayout:not null})
			this.candidates.Add(JsonSerializer.Deserialize<Layout>(sample.PreviewLayout,Recipe.Json)!);
		if (this.baseline is not null)
			this.candidates.Add(this.baseline);
		foreach (var r in this.db.Rules())
			this.candidates.Add(r.Plan.Input!);
		if (sample is { Raw:true,Issue:"" })
		{
			if (sample.Revision == this.candidateRevision)
				this.candidates.AddRange(this.lastCandidates);
			else
				_ = this.FindCandidatesAsync(sample);
		}
		this.UpdateCandidates();
		var proposed = this.baseline ?? this.candidates.FirstOrDefault() ?? this.saved.Input;
		if (!this.dirtyLayout)
		{
			this.layout = proposed;
			this.Populate(new JsonObject { ["layout"] = JsonNode.Parse(JsonSerializer.Serialize(proposed ??
				new Layout { Format="RAW16", Width=0, Height=0, RowStrideBytes=0, EffectiveBits=10, WhiteLevelDn=1023,
					CfaAtFileOrigin="UNKNOWN" },Recipe.Json)) },true);
		}
		var count = sample is {Raw:true} && proposed?.Fits(sample.Bytes) == true ? proposed.ResolveFrames(sample.Bytes) : 1;
		this.syncing = true;
		this.Box("SampleFrame").ItemsSource = Enumerable.Range(1,count).Select(f=>$"{f} / {count}").ToArray();
		this.Box("SampleFrame").SelectedIndex = sample?.Id==this.origin?.Id && this.originFrame<count ? this.originFrame : 0;
		this.syncing = false;
		this.Text("LayoutHint").Text = this.baseline is null ? "候选预览 · 未应用。请核对原点 CFA、黑白电平与帧布局。" : "已生效   "+LayoutLabel(this.baseline);
		this.Refresh();
	}

	long candidateRevision;
	Layout[] lastCandidates = [];

	async Task FindCandidatesAsync(ResultRow sample)
	{
		var known = Library.ParseSizes(this.db.Preference("raw-sizes") ?? Library.DefaultSizes);
		try
		{
			var detected = await Task.Run(() =>
			{
				using var input = File.OpenRead(sample.PathName);
				return RawLayoutDetection.Detect(input,sample.PathName,CancellationToken.None,known,true);
			});
			if (this.Sample != sample || !this.IsVisible || detected is null)
				return;
			var index = this.Box("Candidates").SelectedIndex;
			this.candidateRevision = sample.Revision;
			this.lastCandidates = detected.Candidates.Select(c=>c.AsLayout()).OfType<Layout>().ToArray();
			this.candidates.AddRange(this.lastCandidates);
			this.UpdateCandidates();
			if (index >= 0)
				this.Box("Candidates").SelectedIndex=index;
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
		{
			if (this.Sample == sample)
				this.Text("LayoutHint").Text = ex.Message;
		}
	}

	void UpdateCandidates()
	{
		var list = this.candidates.DistinctBy(l=>(l.Width,l.Height,l.RowStrideBytes,l.Format,l.Bits,l.BigEndian,l.LeftAligned,l.CfaAtFileOrigin)).ToArray();
		this.candidates.Clear();
		this.candidates.AddRange(list);
		this.Box("Candidates").ItemsSource = list.Select(l=>LayoutLabel(l)+(l.Format=="RAW16" ? (l.BigEndian ? " BE":" LE")+(l.LeftAligned ? " MSB":" LSB") : "")).ToArray();
		this.Box("Candidates").SelectedIndex = list.Length > 0 ? 0 : -1;
		this.Button("Adopt").IsEnabled = list.Length > 0;
	}

	void Adopt()
	{
		if (this.Box("Candidates").SelectedIndex < 0)
			return;
		var candidate = this.candidates[this.Box("Candidates").SelectedIndex];
		this.syncing = true;
		var json = JsonNode.Parse(JsonSerializer.Serialize(candidate,Recipe.Json))!;
		foreach (var field in new[] {"width","height","rowStrideBytes","effectiveBits","format","bigEndian","leftAligned","cfaAtFileOrigin"})
		{
			if (field=="cfaAtFileOrigin" && candidate.CfaAtFileOrigin=="UNKNOWN")
				continue;
			this.Set("layout."+field,json[field]!.ToString());
		}
		this.syncing = false;
		this.dirtyLayout = true;
		this.Refresh();
		this.Feedback("候选待应用。已保留黑白电平、有效区和帧布局，未启动分析。");
	}

	Layout ReadLayout()
	{
		var root = new JsonObject { ["layout"] = new JsonObject() };
		this.ApplyFields(root,true);
		var layout = root["layout"]!.Deserialize<Layout>(Recipe.Json)!;
		layout.Validate();
		return layout;
	}

	void Refresh()
	{
		if (this.syncing || this.Box("ScopeChoice").SelectedIndex < 0 || this.writing)
			return;
		this.pending?.Cancel();
		++this.generation;
		this.invalid = "";
		var test = this.testTask;
		var primary = this.Button("Primary");
		var scene = this.action == FileAction.Scene;
		var single = this.Box("ScopeChoice").SelectedIndex == 0;
		this.Button("TestTask").Content = this.changed.Count>0 ? "测试参数 ●" : "测试参数";
		this.Button("FileTask").Content = this.dirtyScene || this.dirtyLayout ? "文件与解析 ●" : "文件与解析";
		this.Text("PlanTitle").Text = $"当前方案  {this.saved.RecipeId}   ·   V{this.saved.Revision}     {(this.changed.Count>0 ? $"编辑中 · 未应用 {this.changed.Count} 项" : this.saved.Revision>0 ? "已保存" : "项目初始值")}";
		this.Text("PlanTitle").SetValue(ToolTip.TipProperty,this.Text("PlanTitle").Text);
		this.Button("Preview").IsEnabled = !test || this.Sample is { Issue:"" };
		this.Check("Simulate").IsEnabled = this.dirtyLayout;
		var simulate = this.dirtyLayout && this.Check("Simulate").IsChecked == true;
		try
		{
			if (!test && this.action is FileAction.Layout or FileAction.Default || test && simulate)
				this.layout = this.ReadLayout();
			if (test)
			{
				this.editing = this.ReadTests();
				this.UpdateTests();
			}
		}
		catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException or OverflowException or ArgumentException)
		{
			this.invalid = ex.Message;
		}
		if (!test && this.invalid.Length==0 && this.action is FileAction.Default or FileAction.Layout && this.Sample is {Raw:true} sample && this.layout is { } l && l.Fits(sample.Bytes))
		{
			var number=l.ResolveFrames(sample.Bytes);
			var frames=this.Box("SampleFrame");
			if (frames.ItemCount != number)
			{
				this.syncing=true;
				var selected=this.FrameIndex;
				frames.ItemsSource=Enumerable.Range(1,number).Select(i=>$"{i} / {number}").ToArray();
				frames.SelectedIndex=Math.Min(selected,number-1);
				this.syncing=false;
			}
		}
		var current = this.targets.Any(r=>r.Id==this.origin?.Id) ? "含当前文件" : this.Sample is null ? "无样本" : "已切至组内样本";
		var summary = this.Text("ScopeSummary");
		primary.IsEnabled = this.invalid.Length==0;
		if (test)
		{
			summary.Text = $"项目测试方案 · V{this.saved.Revision}    样本范围 {this.targets.Length} 张    {current}    已修改 {this.changed.Count} 项";
			primary.Content = "保存测试方案";
			this.Feedback(this.dirtyLayout ? simulate ? "模拟新解析 · 未应用" : "解析页有未提交修改，试算仍使用已生效解析。" : "保存后用于后续手工分析，文件指定、历史记录和自动规则保持不变。");
		}
		else
		{
			var target = this.action == FileAction.Default ? this.rows.ToArray() : this.targets;
			var layout = this.action is FileAction.Scene or FileAction.Remove ? null : this.layout;
			var chosen = scene ? this.SceneValue : null;
			var skipped = new List<string>();
			var reasons = new Dictionary<string,int>();
			foreach (var r in target)
			{
				var reason = this.action==FileAction.Default && r.Template is not null ? "保留已有指定" :
					Catalog.SkipReason(r,layout,chosen,single && this.action!=FileAction.Default);
				if (reason is null)
					continue;
				skipped.Add($"{r.RelativePath}   ·   {reason}");
				reasons[reason] = reasons.GetValueOrDefault(reason)+1;
			}
			this.eligible = this.invalid.Length==0 ? target.Length-skipped.Count : 0;
			this.breakdown = string.Join("\n",skipped);
			var n = this.eligible;
			var lockOne = single && this.Sample?.LayoutSource==Catalog.Locked;
			summary.Text = $"命中 {target.Length} 张    可应用 {n} 张    跳过 {skipped.Count} 张    ·    {current}     "+string.Join("   ",reasons.Select(p=>$"{p.Key} {p.Value}"));
			primary.Content = this.action switch
			{
				FileAction.Default => "设为项目默认解析",
				FileAction.Remove => $"移除 {n} 个文件的指定解析",
				FileAction.Scene when chosen=="mean" => $"按均值确认 {n} 个文件",
				FileAction.Scene => $"设置 {n} 个文件为"+new[]{"","亮场","暗场","其他","待确认"}[this.Box("Scene").SelectedIndex],
				_ when lockOne => "替换此文件的指定解析",
				_ => $"应用解析到 {n} 个文件",
			};
			primary.IsEnabled = primary.IsEnabled && (n>0 || this.action==FileAction.Default);
			var difference = layout is null ? "" : $"原解析   {(this.baseline is null ? "待确认" : LayoutLabel(this.baseline))}\n新解析   {LayoutLabel(layout)}\n默认黑电平   {string.Join(",",layout.BlackLevelDn)} DN    白电平 {layout.WhiteLevelDn} DN";
			if (this.action==FileAction.Remove)
			{
				var rules = this.db.Rules();
				var counts = target.Where(r=>Catalog.SkipReason(r,null,null,single) is null).GroupBy(r=>
					rules.Count(rule=>rule.Matches(r.RelativePath) && rule.Plan.Input!.Fits(r.Bytes)) switch
					{ 1 => "规则候选", >1 => "规则冲突", _ => this.saved.Input?.Fits(r.Bytes)==true ? "项目默认" : "待确认" });
				difference = "恢复后预计    "+string.Join("    ",counts.Select(g=>$"{g.Key} {g.Count()} 张"));
			}
			this.Text("ChangeSummary").Text = scene ? $"亮场 {target.Count(r=>r.Prediction=="Light")}   暗场 {target.Count(r=>r.Prediction=="Dark")}   ·   按路径及均值证据核对" : difference;
			this.Feedback(n==0 && this.action!=FileAction.Default ? "当前范围无可写文件，请查看明细。" : scene
				? "只更新场景，解析和测试方案保持不变。不会启动分析。" : "只更新解析，场景、测试方案和历史结果保持不变。不会启动分析。");
		}
		if (this.invalid.Length>0)
		{
			this.Feedback(this.invalid,true);
			this.Text("TrialTitle").Text = "上次试算 · 当前输入无效";
			this.Text("CompactResult").Text = "上次试算 · 当前输入无效";
			return;
		}
		if (!test || this.Check("AutoTrial").IsChecked==true)
			_ = this.TrialAsync(true);
		else
			this.Text("TrialTitle").Text = "上次试算 · 点击重新计算";
	}
}
