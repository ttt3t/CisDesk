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
	// The worker reports snapshots. A UI timer paints the newest one without queuing a callback per file.
	sealed record OperationStep(string Title, int Done = 0, int Total = 0, string Detail = "");

	volatile OperationStep step = new("");

	async Task ShowTextAsync(string title,string text)
	{
		var dialog = new DeskDialog(title,760,510);
		dialog.Body.Children.Add(new TextBox { Text=text, IsReadOnly=true, TextWrapping=TextWrapping.Wrap, AcceptsReturn=true, Height=380 });
		dialog.Actions.Children.Clear();
		dialog.Action("关闭",dialog.Close);
		await dialog.ShowDialog(this);
	}

	async Task<bool> ConfirmAsync(string title,string body,string label)
	{
		var dialog = new DeskDialog(title,610,300);
		dialog.Body.Children.Add(Hint(body));
		dialog.Action(label,()=>dialog.Close(true),true);
		return await dialog.ShowDialog<bool>(this);
	}

	async Task CommitAsync()
	{
		if (this.writing)
			return;
		this.Refresh();
		if (!this.Button("Primary").IsEnabled)
			return;
		if (this.testTask)
		{
			var replaced = TestSuite.Ids.Where(id=>this.saved.Tests![id].Black.Dn?.Distinct().Count()>1
				&& this.editing.Tests![id].Black.Dn?.Distinct().Count()==1).ToArray();
			if (replaced.Length>0 && !await this.ConfirmAsync("核对四通道覆盖",string.Join("\n",replaced.Select(id=>
				$"{id}   {Level(this.saved.Tests![id].Black.Dn)} → {Level(this.editing.Tests![id].Black.Dn)}")),"保存为单值"))
				return;
			this.saved = this.db.SaveTests(this.editing);
			this.editing = this.saved;
			this.changed.Clear();
			this.Refresh();
			this.Feedback($"测试方案 V{this.saved.Revision} 已保存。解析、场景和自动规则未改动，未启动分析。");
		}
		else
		{
			var choice = this.action;
			var single = this.Box("ScopeChoice").SelectedIndex == 0;
			var scope = this.targets;
			var scene = choice == FileAction.Scene ? this.SceneValue : null;
			var template = choice is FileAction.Default or FileAction.Layout ? this.layout : null;
			if (choice is FileAction.Default or FileAction.Remove || this.Box("ScopeChoice").SelectedIndex==6 ||
				scope.Any(r=>Catalog.SkipReason(r,template,scene,single) is null && (scene is null ? r.Template is not null : r.Scene is not null)))
			{
				if (!await this.ConfirmAsync("核对范围与覆盖",this.Text("ScopeSummary").Text+"\n"+this.Text("ChangeSummary").Text,
					this.Button("Primary").Content!.ToString()!))
					return;
			}
			if (choice == FileAction.Default)
			{
				this.dirtyLayout = false;
				await this.MutateAsync(()=>this.db.SetDefault(template),"已保存项目默认解析");
			}
			else
			{
				var expected = this.eligible;
				var written = scope.Where(r=>Catalog.SkipReason(r,template,scene,single) is null).ToArray();
				await this.MutateAsync(()=>
				{
					this.db.Confirm(scope,template,scene,single, n =>
						this.step = new(choice == FileAction.Scene ? "写入场景" : "核对并写入解析",n,expected));
					if (choice == FileAction.Scene)
						this.dirtyScene = false;
					else
						this.dirtyLayout = false;
					this.receipt = $"上次操作 · 已应用 {expected} 张\n"+string.Join("\n",written.Select(r=>r.RelativePath));
				},$"已应用 {expected} 张，跳过 {scope.Length-expected} 张 · 可查看明细或撤销",refresh:choice!=FileAction.Scene, revisions:written.Select(r=>r.Revision).ToHashSet());
			}
		}
		if (!this.dirtyLayout && !this.dirtyScene && this.changed.Count==0)
		{
			this.db.Remember("pending-editor","");
			this.Button("Restore").IsVisible=false;
		}
	}

	async Task MutateAsync(Action update, string message, bool force = false, bool refresh = true, bool run = false,
		IReadOnlySet<long>? revisions = null)
	{
		if (this.writing)
			return;
		this.writing = true;
		this.pending?.Cancel();
		var scope = this.Box("ScopeChoice").SelectedIndex;
		var scroll = this.Get<ScrollViewer>("Scroller").Offset;
		var sample = this.Sample?.Id;
		var frame = this.FrameIndex;
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var strip = this.Get<StackPanel>("OperationProgress");
		var bar = this.Get<ProgressBar>("OperationBar");
		var stage = this.Text("OperationStage");
		var count = this.Text("OperationCount");
		var elapsed = this.Text("OperationTime");
		var controls = new Control[] { this.Get<Border>("EditorToolbar"), this.Get<StackPanel>("SelectionBar"),
			this.Get<Grid>("Columns"), this.Get<StackPanel>("EditorActions") };
		foreach (var control in controls)
			control.IsEnabled = false;
		this.step = revisions is null ? new("准备更新") : new(refresh ? "核对并写入解析" : "写入场景",0,revisions.Count);
		this.Button("Primary").Content = "正在处理…";
		this.Feedback(run ? "按已保存的自动规则执行。" : "正在更新项目，原图保持只读。");
		strip.IsVisible = true;
		void Paint()
		{
			var state = this.step;
			stage.Text = state.Title;
			bar.IsIndeterminate = state.Total == 0;
			if (state.Total > 0)
			{
				bar.Value = 100d * state.Done / state.Total;
				count.Text = $"{state.Done:N0} / {state.Total:N0} 张    {bar.Value:F0}%     {state.Detail}";
			}
			else
				count.Text = state.Detail;
			elapsed.Text = $"已用 {watch.Elapsed.TotalSeconds:F1} 秒";
		}
		Paint();
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
		timer.Tick += (_,_) => Paint();
		timer.Start();
		var error = "";
		var lib = new Library(this.db);
		string Brightness() => $"亮度复用 {lib.ReusedReadings:N0} 张，重读 {lib.InspectedFiles:N0} 张";
		try
		{
			await Task.Run(async () =>
			{
				update();
				if (refresh)
				{
					this.step = new("读取索引");
					lib.Recognize(CancellationToken.None, n =>
					{
						this.step = n < lib.RecognitionTotal ? new("核对画面亮度",n,lib.RecognitionTotal,Brightness())
							: new("更新亮暗场分组",Detail:Brightness());
					},force:force,applyRules:run || force,revisions:revisions);
				}
				if (run)
				{
					this.step = new("核对自动规则");
					using var engine = new BatchEngine(this.db);
					this.PublishedRun = await lib.AutoAnalyzeAsync(engine,2,p =>
						this.step = new($"自动分析 #{p.RunId}",p.Finished,p.Total,p.File),CancellationToken.None);
				}
				this.step = new("刷新文件列表",Detail:refresh ? Brightness() : "");
				this.rows = this.db.Query(0,new(),0,-1,false).Rows;
				this.saved = this.db.CurrentPlan();
			});
		}
		catch (Exception ex)
		{
			error = ex.GetBaseException().Message;
		}
		finally
		{
			timer.Stop();
			this.writing = false;
			bar.IsIndeterminate = false;
			strip.IsVisible = false;
			foreach (var control in controls)
				control.IsEnabled = true;
		}
		this.knownLayouts.Clear();
		this.SyncGroups(scope);
		var selected = Array.FindIndex(this.samples,r=>r.Id==sample);
		if (selected>=0)
		{
			this.Box("Sample").SelectedIndex=selected;
			if (frame<this.Box("SampleFrame").ItemCount)
				this.Box("SampleFrame").SelectedIndex=frame;
		}
		this.Get<ScrollViewer>("Scroller").Offset=scroll;
		var stats = refresh ? $" · {Brightness()}" : "";
		this.Feedback(error.Length>0 ? error : $"{message}{stats} · 用时 {watch.Elapsed.TotalSeconds:F1} 秒"
			+ (run ? $" · 运行 #{this.PublishedRun}" : " · 未启动分析。"), error.Length>0);
	}

	async Task AskCloseAsync()
	{
		var dialog = new DeskDialog("有未提交修改",565,210);
		dialog.Body.Children.Add(Hint("保留的编辑仅供下次恢复，批量分析和自动规则不会使用它。"));
		dialog.Actions.Children.Clear();
		dialog.Action("返回编辑",()=>dialog.Close(0));
		dialog.Action("放弃未提交修改",()=>dialog.Close(1));
		dialog.Action("保留编辑稍后继续",()=>dialog.Close(2),true);
		var choice = await dialog.ShowDialog<int>(this);
		if (choice==0)
			return;
		var data = this.inputs.Keys.Where(k=>k.StartsWith("layout.") ? this.dirtyLayout : this.changed.Count>0)
			.ToDictionary(k=>k,this.Value);
		if (this.changed.Count>0)
			data["planName"]=this.Get<TextBox>("PlanName").Text ?? "";
		if (this.dirtyScene)
			data["scene"]=this.Box("Scene").SelectedIndex.ToString();
		this.db.Remember("pending-editor",choice==2 ? JsonSerializer.Serialize(data) : "");
		this.allowClose = true;
		this.Close();
	}

	void Restore()
	{
		var data = JsonSerializer.Deserialize<Dictionary<string,string>>(this.db.Preference("pending-editor")!)!;
		this.syncing = true;
		foreach (var (key,value) in data)
		{
			if (key=="planName")
				this.Get<TextBox>("PlanName").Text = value;
			else if (key=="scene")
				this.Box("Scene").SelectedIndex=int.Parse(value);
			else if (this.inputs.ContainsKey(key))
			{
				if (key.StartsWith("layout."))
					this.dirtyLayout = true;
				else if (this.Value(key)!=value)
					this.changed.Add(key.Split('.')[1]);
				this.Set(key,value);
			}
		}
		this.syncing = false;
		this.Button("Restore").IsVisible=false;
		this.Refresh();
		this.Feedback("已恢复上次未完成编辑 · 未应用。请重新核对目标范围。");
	}

	void Versions()
	{
		var menu = new ContextMenu();
		foreach (var item in this.db.Plans())
		{
			var entry = new MenuItem { Header=$"V{item.Revision}    {item.RecipeId}    复制为新方案" };
			entry.Click += (_,_) => this.CopyPlan(item);
			menu.Items.Add(entry);
		}
		if (this.origin?.Plan is { } history)
		{
			var copy = new MenuItem { Header=$"历史结果 #{this.origin.RunId} · 复制为新方案" };
			copy.Click += (_,_)=>this.CopyPlan(Recipe.Parse(history));
			menu.Items.Add(copy);
		}
		if (menu.Items.Count==0)
			this.Feedback("暂无历史修订，保存测试方案后可在这里恢复。");
		else
			menu.Open(this.Button("Versions"));
	}

	void CopyPlan(Recipe source)
	{
		this.LoadTests(source.Upgrade() with { Input=this.saved.Input, Scene=this.saved.Scene, RecipeId=source.RecipeId+" · 副本" });
		this.changed.UnionWith(TestSuite.Ids);
		this.Switch(true);
		this.Feedback("参数已复制到编辑区，保存后创建新修订。");
	}

	async Task ChannelsAsync()
	{
		var id=this.currentTest;
		var key=$"tests.{id}.black";
		var savedLevels=this.editing.Tests!.Effective(id).Black.Dn ?? this.Sample?.Resolve(this.saved).Input?.BlackLevelDn;
		var dialog=new DeskDialog("分通道黑电平 · 原始 DN",610,300);
		var panel=new WrapPanel();
		var boxes=new List<TextBox>();
		foreach (var channel in new[] {"R","Gr","Gb","B"})
		{
			var box = new TextBox { Text=savedLevels?[boxes.Count].ToString(), TextAlignment=TextAlignment.Right };
			boxes.Add(box);
			panel.Children.Add(Field(channel+" · DN",box,123));
		}
		dialog.Body.Children.Add(Hint("按 R、Gr、Gb、B 顺序输入。也可将四个值直接粘贴到总览。"));
		dialog.Body.Children.Add(panel);
		dialog.Action("设为独立值",()=>
		{
			if (boxes.All(box=>int.TryParse(box.Text,out var dn)&&dn is >=0 and <65535))
				dialog.Close(true);
			else
				dialog.Message.Text="请完整填写四个非负整数。";
		},true);
		if (await dialog.ShowDialog<bool>(this))
			this.Set(key,string.Join(",",boxes.Select(b=>b.Text)));
	}

	async Task CopyBlackAsync()
	{
		var key = $"tests.{this.currentTest}.black";
		var value = this.Value(key);
		var dialog = new DeskDialog("复制黑电平 · 各项保持独立",540,370);
		var picks = new List<CheckBox>();
		foreach (var id in TestSuite.Ids.Where(x=>x!=this.currentTest && x!="cluster"))
		{
			var target = $"tests.{id}.black";
			var check = new CheckBox { Tag=target, Content=$"{TestSuite.Titles[Array.IndexOf(TestSuite.Ids,id)]}     {this.Value(target)} → {value}" };
			dialog.Body.Children.Add(check);
			picks.Add(check);
		}
		dialog.Action("复制到勾选项",()=>dialog.Close(true),true);
		if (await dialog.ShowDialog<bool>(this))
		{
			foreach (var pick in picks.Where(p=>p.IsChecked==true))
				this.Set((string)pick.Tag!,value);
		}
	}

	void More()
	{
		var menu = new ContextMenu();
		void Add(string text,Func<Task> run)
		{
			var item = new MenuItem { Header=text };
			item.Click += async (_,_) =>
			{
				try { await run(); }
				catch (Exception ex) { this.Feedback(ex.GetBaseException().Message,true); }
			};
			menu.Items.Add(item);
		}
		Add("移除指定解析，恢复默认",()=>
		{
			this.Box("Purpose").SelectedIndex=2;
			this.SetAction();
			return Task.CompletedTask;
		});
		Add("项目规则…",this.RuleAsync);
		Add("换算旧版外部 Shading 规格…",this.ConvertSpecificationAsync);
		Add("立即运行自动规则匹配项",async ()=>
		{
			if (await this.ConfirmAsync("运行自动规则","使用各条已保存规则的固定参数分析匹配项，跳过已有结果。","立即运行"))
				await this.MutateAsync(()=>{},"规则检查完成",run:true);
		});
		Add("导入方案 JSON…",async ()=>
		{
			var paths=await this.StorageProvider.OpenFilePickerAsync(new() { Title="导入测试方案",AllowMultiple=false });
			if (paths.FirstOrDefault()?.TryGetLocalPath() is { } path)
				this.CopyPlan(Recipe.Parse(await File.ReadAllTextAsync(path,CancellationToken.None)));
		});
		Add("导出方案 JSON…",async ()=>
		{
			var recipe=this.ReadTests();
			var target=await this.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName="recipe.json", DefaultExtension="json" });
			if (target?.TryGetLocalPath() is { } path)
				await File.WriteAllTextAsync(path,recipe.Serialize(true),CancellationToken.None);
		});
		Add("高级 JSON…",async ()=>
		{
			var dialog = new DeskDialog("测试参数 JSON · 不覆盖指定解析",800,620);
			var text = new TextBox { Text=this.ReadTests().Serialize(true), AcceptsReturn=true, Height=460, FontFamily=new("Consolas") };
			dialog.Body.Children.Add(text);
			dialog.Action("载入编辑区",()=>dialog.Close(true),true);
			if (await dialog.ShowDialog<bool>(this))
				this.CopyPlan(Recipe.Parse(text.Text ?? ""));
		});
		menu.Open(this.Button("More"));
	}

	async Task ConvertSpecificationAsync()
	{
		var dialog = new DeskDialog("外部 Shading 规格 · 转为各角 ÷ 中心",650,355);
		var field = Choice([ "CS_RG","CS_BG" ]);
		var low = new TextBox();
		var high = new TextBox();
		var note = new TextBox { PlaceholderText = "可填写规格来源或原始表达式" };
		var confirmed = new CheckBox { Content="已确认外部旧规格按中心色比除以角落色比定义" };
		dialog.Body.Children.Add(Hint("仅用于明确采用旧方向的外部闭区间。当前 Ratio 和其他规格保持不变。换算后先设为只统计，请复核后再启用判定。"));
		dialog.Body.Children.Add(new WrapPanel {Children={Field("指标",field),Field("原下限 L",low),Field("原上限 U",high)}});
		dialog.Body.Children.Add(note);
		dialog.Body.Children.Add(confirmed);
		(double Min, double Max)? interval = null;
		dialog.Action("换算至编辑区",()=>
		{
			if (!confirmed.IsChecked.GetValueOrDefault() || !double.TryParse(low.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var lower)
				|| !double.TryParse(high.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var upper) || LegacyRoi.ConvertRange(lower,upper) is not { } converted)
			{
				dialog.Message.Text="待确认 · 请先确认来源方向并填写正数闭区间。";
				return;
			}
			interval = converted;
			dialog.Close(true);
		},true);
		if (!await dialog.ShowDialog<bool>(this) || !interval.HasValue)
			return;
		var key="tests.colorShading.limits."+(field.SelectedIndex==0 ? "rg" : "bg");
		this.Set("tests.colorShading.mode","statistics");
		this.Set(key+"Min",interval.Value.Min.ToString("R",CultureInfo.InvariantCulture));
		this.Set(key+"Max",interval.Value.Max.ToString("R",CultureInfo.InvariantCulture));
		this.editing=this.editing with { Note=this.editing.Note+$"\n外部规格 {field.SelectedItem} 无量纲，旧方向中心除以角，原区间 [{low.Text},{high.Text}]。{note.Text}" };
		this.SelectTest("colorShading");
		this.Switch(true);
		this.Feedback("换算已填入编辑区 · 只统计，未提交。");
	}

	async Task RuleAsync()
	{
		var rules=this.db.Rules();
		var dialog=new DeskDialog("项目规则 · 固定引用已保存测试方案",730,490);
		var tokens=new TextBox { PlaceholderText="路径关键词，用空格分隔" };
		var scenes=Choice([ "亮场","暗场","未知" ]);
		var auto=new CheckBox { Content="以后扫描时自动分析匹配项" };
		var old=Choice(rules.Select(r=>$"{r.Token}  ·  V{r.Plan.Revision}  {r.Plan.Scene}").ToArray());
		var input=this.ReadLayout();
		dialog.Body.Children.Add(Hint($"方案 V{this.saved.Revision} · {this.saved.RecipeId}    {LayoutLabel(input)}"));
		dialog.Body.Children.Add(Field("匹配词",tokens,560));
		dialog.Body.Children.Add(Field("固定场景",scenes,220));
		dialog.Body.Children.Add(auto);
		dialog.Body.Children.Add(Field("已有规则",old,560));
		tokens.TextChanged += (_,_) =>
		{
			var test=new ImportRule(tokens.Text ?? "",this.saved);
			var matches=this.rows.Where(r=>r.Raw && test.Matches(r.RelativePath) && input.Fits(r.Bytes)).ToArray();
			dialog.Message.Text=$"影响已有规则 {rules.Count(r=>r.Token==test.Token)} 条    命中 {matches.Length} 张    "+string.Join("、",matches.Take(2).Select(r=>r.Name));
		};
		dialog.Action("停用选中规则",()=>dialog.Close(2)).IsEnabled=rules.Length>0;
		dialog.Action("保存自动规则",()=>dialog.Close(1),true);
		var answer=await dialog.ShowDialog<int>(this);
		if (answer==1)
			this.db.SaveRule(new(tokens.Text?.Trim() ?? "",this.saved with { Input=input,Scene=new[]{"flat","dark","unknown"}[scenes.SelectedIndex] },auto.IsChecked==true));
		else if (answer==2)
			this.db.SaveRule(rules[old.SelectedIndex],false);
		else
			return;
		this.Feedback("规则已更新 · 未执行批量分析。");
	}
}
