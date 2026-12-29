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

sealed partial class RecipeEditor : Window
{
	enum FileAction { Layout, Scene, Default, Remove }

	readonly Catalog db;
	readonly ResultRow? origin;
	readonly int originFrame;
	readonly HashSet<long> picked;
	readonly HashSet<long> hits;
	readonly Dictionary<string,Control> inputs = [];
	readonly Dictionary<string,string> kinds = [];
	readonly Dictionary<string,string[]> choices = [];
	readonly Dictionary<string,string> captions = [];
	readonly Dictionary<string,StackPanel> pages = [];
	readonly Dictionary<string,TextBlock> effective = [];
	readonly Dictionary<string,TextBlock> values = [];
	readonly Dictionary<string,Button> tabs = [];
	readonly HashSet<string> changed = [];
	readonly Dictionary<string,string> lastFocus = [];
	readonly List<Layout> candidates = [];
	readonly Dictionary<(string? Template,long Bytes), Layout?> knownLayouts = [];
	readonly List<(string Title,ResultRow[] Items)> groups = [];
	ResultRow[] targets = [];
	ResultRow[] samples = [];
	List<ResultRow> rows;
	Recipe saved;
	Recipe editing;
	Layout? baseline;
	Layout? layout;
	FileAction action;
	bool testTask;
	bool syncing = true;
	bool allowClose;
	bool writing;
	bool dirtyLayout;
	bool dirtyScene;
	string currentTest = "ratio";
	string invalid = "";
	string breakdown = "";
	string receipt = "";
	string calculation = "";
	int eligible;
	int generation;
	CancellationTokenSource? pending;
	internal long PublishedRun { get; private set; }

	internal RecipeEditor(Catalog db, List<ResultRow> rows, ResultRow? origin, int frame, HashSet<long> picked, HashSet<long> hits, bool filtered, string task)
	{
		this.db = db;
		this.rows = rows;
		this.origin = origin;
		this.originFrame = frame;
		this.picked = picked;
		this.hits = hits;
		this.saved = db.CurrentPlan();
		this.editing = this.saved;
		AvaloniaXamlLoader.Load(this);
		this.BuildLayout();
		this.BuildTests();
		this.LoadTests(this.saved);
		this.Box("Purpose").ItemsSource = new[] { "指定给所选文件", "项目默认", "移除指定，恢复默认" };
		this.Box("Purpose").SelectedIndex = 0;
		this.Box("Scene").ItemsSource = new[] { "按各图均值确认", "亮场 · Light", "暗场 · Dark", "其他", "待确认" };
		this.Box("Scene").SelectedIndex = 0;
		this.action = task == "scene" ? FileAction.Scene : FileAction.Layout;
		this.testTask = task is not ("layout" or "scene") || origin is { Raw:false } && !rows.Any(r=>r.Raw);
		if (TestSuite.Ids.Contains(task))
			this.currentTest = task;
		if (!rows.Any(r=>r.Raw))
			this.currentTest = "image";
		this.Check("UseMean").IsChecked = this.saved.Scene == "unknown";
		this.Button("FileTask").Click += (_,_) => this.Switch(false);
		this.Button("TestTask").Click += (_,_) => this.Switch(true);
		this.Button("Images").Click += (_,_) => this.SelectTest("image");
		this.Button("LayoutTask").Click += (_,_) => this.SetAction();
		this.Button("SceneTask").Click += (_,_) => { this.action = FileAction.Scene; this.Switch(false); };
		this.Button("More").Click += (_,_) => this.More();
		this.Button("Versions").Click += (_,_) => this.Versions();
		this.Button("CopyBlack").Click += async (_,_) => await this.CopyBlackAsync();
		this.Button("Reasons").Click += async (_,_) => await this.ShowTextAsync("文件明细", this.breakdown + "\n" + this.receipt);
		this.Button("Channels").Click += async (_,_) => await this.ChannelsAsync();
		this.Button("CompactInspect").Click += async (_,_) => await this.ShowTextAsync("当前帧 · 区域与计算明细",this.calculation);
		this.Button("Inspect").Click += async (_,_) => await this.ShowTextAsync("当前帧 · 区域与计算明细",this.calculation);
		this.Button("Restore").IsVisible = !string.IsNullOrEmpty(db.Preference("pending-editor"));
		this.Button("Restore").Click += (_,_) => this.Restore();
		this.Button("CloseEditor").Click += (_,_) => this.Close();
		this.Button("Adopt").Click += (_,_) => this.Adopt();
		this.Button("Adopt").IsEnabled = false;
		this.Button("Primary").Click += async (_,_) => await this.CommitAsync();
		this.Button("Preview").Click += async (_,_) =>
		{
			if (this.testTask)
				await this.TrialAsync(false);
			else
				await this.ShowTextAsync("预览变化 · 不写入文件",this.Text("ChangeSummary").Text + "\n" + this.breakdown);
		};
		this.Button("Undo").Click += async (_,_) => await this.MutateAsync(() => this.db.UndoConfirmation(), "已撤销仍匹配的分组修改");
		this.Button("Reidentify").Click += async (_,_) => await this.MutateAsync(() => { }, "已重新识别", true);
		this.Box("ScopeChoice").SelectionChanged += (_,_) => { if (!this.syncing) this.SetScope(); };
		this.Box("Sample").SelectionChanged += (_,_) => { if (!this.syncing) this.SetSample(); };
		this.Box("SampleFrame").SelectionChanged += (_,_) => { if (!this.syncing) this.Refresh(); };
		this.Box("Scene").SelectionChanged += (_,_) => { this.dirtyScene = true; this.Refresh(); };
		this.Box("Purpose").SelectionChanged += (_,_) => this.SetAction();
		foreach (var name in new[] { "UseMean","Simulate","AutoTrial" })
			this.Check(name).IsCheckedChanged += (_,_) => this.Refresh();
		this.Get<TextBox>("PlanName").PropertyChanged += (_,e) =>
		{
			if (e.Property == TextBox.TextProperty && !this.syncing)
			{
				this.changed.Add("name");
				this.Refresh();
			}
		};
		this.Opened += (_,_) =>
		{
			var screen = this.Screens.ScreenFromWindow(this);
			if (screen is not null)
			{
				this.MaxHeight = Math.Max(510,screen.WorkingArea.Height/screen.Scaling-55);
				this.MaxWidth = Math.Max(740,screen.WorkingArea.Width/screen.Scaling-32);
			}
			this.SyncGroups(picked.Count > 1 ? 1 : filtered ? 2 : 0);
			this.SelectTest(this.currentTest);
			this.Switch(this.testTask);
		};
		this.SizeChanged += (_,e) =>
		{
			var compact = e.NewSize.Width < 1080;
			this.Get<Grid>("Columns").ColumnDefinitions[1].Width = new(compact ? 0 : 318);
			this.Get<Border>("PreviewPanel").IsVisible = !compact;
			this.Get<Grid>("CompactPanel").IsVisible = compact;
		};
		this.AddHandler(KeyDownEvent, async (_, e) =>
		{
			if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
			{
				e.Handled = true;
				if (this.testTask)
					await this.CommitAsync();
			}
			if (e.Source is TextBox box && box.Name is { } name && e.Key is Key.Escape or Key.Enter)
			{
				e.Handled = true;
				if (e.Key == Key.Escape && this.lastFocus.TryGetValue(name, out var old))
					box.Text = old;
				else
					this.lastFocus[name] = box.Text ?? "";
			}
		}, Avalonia.Interactivity.RoutingStrategies.Tunnel);
		this.Closing += (_,e) =>
		{
			if (this.allowClose)
				return;
			if (this.writing)
			{
				e.Cancel = true;
				return;
			}
			if (this.dirtyLayout || this.dirtyScene || this.changed.Count > 0)
			{
				e.Cancel = true;
				Dispatcher.UIThread.Post(async () => await this.AskCloseAsync());
			}
		};
		this.Closed += (_,_) => { this.pending?.Cancel(); this.Get<FrameCanvas>("TrialCanvas").Clear(); };
	}

	Button Button(string id) => this.Get<Button>(id);
	ComboBox Box(string id) => this.Get<ComboBox>(id);
	CheckBox Check(string id) => this.Get<CheckBox>(id);
	TextBlock Text(string id) => this.Get<TextBlock>(id);
	ResultRow? Sample => this.samples.ElementAtOrDefault(this.Box("Sample").SelectedIndex);
	int FrameIndex => Math.Max(0,this.Box("SampleFrame").SelectedIndex);
	string SceneValue => new[] { "mean","flat","dark","other","unknown" }[this.Box("Scene").SelectedIndex];

	void SetAction()
	{
		this.action = this.Box("Purpose").SelectedIndex switch { 1 => FileAction.Default, 2 => FileAction.Remove, _ => FileAction.Layout };
		this.Switch(false);
	}

	void Switch(bool testing)
	{
		this.testTask = testing;
		this.Button("FileTask").Classes.Set("active",!testing);
		this.Button("TestTask").Classes.Set("active",testing);
		this.Button("LayoutTask").Classes.Set("active",this.action != FileAction.Scene);
		this.Button("SceneTask").Classes.Set("active",this.action == FileAction.Scene);
		this.Get<StackPanel>("FilesBody").IsVisible = !testing;
		this.Get<StackPanel>("TestsBody").IsVisible = testing;
		this.Get<StackPanel>("ScenePanel").IsVisible = this.action == FileAction.Scene;
		this.Box("Purpose").IsVisible = this.action != FileAction.Scene;
		this.Get<StackPanel>("LayoutPanel").IsVisible = this.action is FileAction.Layout or FileAction.Default;
		this.Box("ScopeChoice").IsEnabled = testing || this.action != FileAction.Default;
		this.Button("Preview").Content = testing ? "试算当前帧" : "预览变化";
		this.Get<ScrollViewer>("Scroller").ScrollToHome();
		this.Refresh();
	}

	void Feedback(string text, bool error = false)
	{
		var target = this.Text("Feedback");
		target.Text = text;
		target.Foreground = Brush.Parse(error ? "#AF3928" : "#006C63");
		ToolTip.SetTip(target,text);
	}
}
