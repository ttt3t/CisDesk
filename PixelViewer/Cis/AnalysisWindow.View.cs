using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using global::Cis.Codecs;
using global::Cis.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Frame = global::Cis.Core.Frame;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	// Only explicit choices persist. Direct and held keys are scoped to a single frame.
	sealed record DisplayChoice(bool Color = true, bool Bayer = true, bool Nearest = false);
	sealed record ViewerPreference(bool? Marks, string[] Layers, DisplayChoice Raw, DisplayChoice Image)
	{
		internal static ViewerPreference Defaults => new(null, [ "亮点", "暗点", "坏行", "坏列", "簇框", "人工", "选中框" ], new(), new());
	}

	static readonly string[] LayerNames = [ "亮点", "暗点", "坏行", "坏列", "簇框", "ROI", "人工", "编号", "差异", "选中框" ];
	readonly HashSet<Key> held = [];
	ViewerPreference preference = ViewerPreference.Defaults;
	bool direct;
	bool defectEntry;
	bool full;
	bool applying;
	long previewCompare;
	internal readonly List<AnalysisWindow> Viewers = [];
	byte[]? displayed;
	CancellationTokenSource? rendering;
	DisplayChoice ChoiceFor(Frame f) => f.Raw ? this.preference.Raw : this.preference.Image;

	void SetupViewer()
	{
		this.canvas.Focusable = true;
		this.canvas.SizeChanged += (_, _) => this.UpdateInfo();
		this.reference.SizeChanged += (_, _) => this.UpdateInfo();
		this.SetChoices("Method", [ "双线性", "最近邻" ]);
		this.canvas.LostFocus += (_, _) => this.ReleaseKeys();
		this.Deactivated += (_, _) => this.ReleaseKeys();
		this.AddHandler(KeyUpEvent, (_, e) =>
		{
			if (this.held.Remove(e.Key) && e.Key == Key.H)
				this.UpdateMarks();
		}, Avalonia.Interactivity.RoutingStrategies.Tunnel);
		foreach (var (name, key) in new[] { ("Marks", Key.M), ("Color", Key.C), ("Demosaic", Key.D) })
			this.Get<CheckBox>(name).IsCheckedChanged += (_, _) =>
			{
				if (!this.applying)
					this.SwitchView(key);
			};
		this.Get<ComboBox>("Method").SelectionChanged += (_, _) =>
		{
			if (!this.applying && this.canvas.Data is { Raw:true })
			{
				this.preference = this.preference with { Raw = this.preference.Raw with { Nearest = this.Get<ComboBox>("Method").SelectedIndex == 1 } };
				this.SaveViewer();
				_ = this.GuardAsync(this.RedrawAsync);
			}
		};
		var menu = new ContextMenu();
		foreach (var (label,key) in new[] { ("标注  M",Key.M), ("彩色  C",Key.C), ("解 Bayer  D",Key.D) })
		{
			var item = new MenuItem { Header = label };
			item.Click += (_, _) => this.SwitchView(key);
			menu.Items.Add(item);
		}
		this.canvas.ContextMenu = menu;
		this.canvas.ViewChanged += this.UpdateInfo;
		this.UpdateMarks();
	}

	void SaveViewer()
	{
		if (!this.full)
			this.catalog?.Remember("viewer/" + Environment.UserName, JsonSerializer.Serialize(this.preference));
	}

	void ReleaseKeys()
	{
		this.held.Clear();
		this.UpdateMarks();
	}

	bool HandleViewKey(KeyEventArgs e)
	{
		if (e.Key == Key.Escape && this.full)
			_ = this.OpenFullAsync();
		else if (e.Key == Key.F && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
			this.Navigate(e.KeyModifiers == KeyModifiers.None ? 1 : -1);
		else if (e.KeyModifiers != KeyModifiers.None)
			return false;
		else if (e.Key is Key.Left or Key.Right && this.full)
			_ = this.GuardAsync(() => this.MoveFileAsync(e.Key == Key.Left ? -1 : 1));
		else if (e.Key is Key.M or Key.C or Key.D or Key.H)
		{
			if (this.held.Add(e.Key))
			{
				if (e.Key == Key.H)
					this.UpdateMarks();
				else
					this.SwitchView(e.Key);
			}
		}
		else
			return false;
		e.Handled = true;
		return true;
	}

	void SwitchView(Key key)
	{
		if (this.canvas.Data is not { } f)
			return;
		if (key == Key.D && (!f.Raw || f.Gray) || key == Key.C && f.Gray)
			return;
		var choice = this.ChoiceFor(f);
		var show = this.preference.Marks ?? this.defectEntry;
		var redrawImage = this.direct || key != Key.M;
		if (this.direct)
		{
			this.direct = false;
			show = false;
			choice = choice with { Bayer = false, Color = false };
			this.gain = 1;
			this.Get<Button>("Gain").Content = "1×";
			this.preference = this.preference with { Marks = false };
		}
		if (key == Key.M)
			this.preference = this.preference with { Marks = !show };
		else
			choice = key == Key.D ? choice with { Bayer = !choice.Bayer } : choice with { Color = !choice.Color };
		this.preference = f.Raw ? this.preference with { Raw = choice } : this.preference with { Image = choice };
		this.SaveViewer();
		this.UpdateMarks();
		if (redrawImage)
		{
			this.loading = true;
			this.Get<ComboBox>("Plane").SelectedIndex = 0;
			this.loading = false;
			_ = this.GuardAsync(this.RedrawAsync);
		}
		this.canvas.Focus();
	}

	void UpdateMarks()
	{
		this.applying = true;
		var enabled = !this.direct && (this.preference.Marks ?? this.defectEntry);
		this.Get<CheckBox>("Marks").IsChecked = enabled;
		var layers = this.preference.Layers.ToHashSet();
		foreach (var c in new[] { this.canvas, this.reference })
		{
			c.HideMarks = !enabled || this.held.Contains(Key.H);
			c.Layers = layers;
			c.InvalidateVisual();
		}
		if (enabled && layers.Count == 0)
			this.Message("标注图层均未勾选，请在图层菜单中选择。");
		var f = this.canvas.Data;
		var color = this.Get<CheckBox>("Color");
		var bayer = this.Get<CheckBox>("Demosaic");
		var method = this.Get<ComboBox>("Method");
		color.IsEnabled = f is { Gray: false };
		bayer.IsEnabled = f is { Raw:true, Gray:false };
		color.IsChecked = color.IsEnabled && !this.direct && this.ChoiceFor(f!).Color;
		bayer.IsChecked = bayer.IsEnabled && !this.direct && this.ChoiceFor(f!).Bayer;
		ToolTip.SetTip(color, color.IsEnabled ? "C · 切换彩色底图" : "当前图像没有已确认的彩色通道");
		ToolTip.SetTip(bayer, bayer.IsEnabled ? "D · 只控制显示插值" : "仅适用于已确认相位的 Bayer RAW");
		method.SelectedIndex = this.preference.Raw.Nearest ? 1 : 0;
		method.IsEnabled = bayer.IsChecked == true;
		this.Get<Button>("Direct").Content = this.direct ? "还原显示" : "像素直看";
		this.Get<Button>("Gain").IsEnabled = this.Get<ComboBox>("Plane").IsEnabled = !this.direct;
		this.applying = false;
		this.UpdateInfo();
	}

	void UpdateInfo()
	{
		if (this.canvas.Data is not { } f || this.selected is not { } row)
			return;
		var option = this.ChoiceFor(f);
		var mode = this.direct ? "像素直看" : f.Gray ? "灰度" : this.Get<ComboBox>("Plane").SelectedIndex > 0 ? "单通道"
			: f.Raw ? option.Bayer ? option.Color ? "解 Bayer 彩色" : "解 Bayer 灰度" : option.Color ? "CFA 分色" : "原采样灰度"
			: option.Color && !f.Gray ? "彩色" : "灰度";
		var scale = this.canvas.PhysicalScale;
		var prefix = this.Get<CheckBox>("Dual").IsChecked == true && this.baseline is not null ? "左 A · 右 B    " : "";
		var info = $"{prefix}{f.Width}×{f.Height}  {f.Bits} bit  {f.Layout?.CfaAtFileOrigin}   {mode}  {scale:P0}";
		var marks = this.canvas.HideMarks ? "无标注" : this.result is null ? "未测量" : this.result.Metrics.SummaryOnly ? "仅摘要" : this.result.Details.Count == 0 ? "无命中" : "已标注";
		this.Get<TextBlock>("ImageInfo").Text = info;
		var label = this.Get<TextBlock>("FileName");
		var description = $"{row.Name}   {row.SceneGroup}   帧 {this.frameIndex + 1}   {f.Layout?.Format ?? row.Type}   {info}  ·  {marks}{(scale < 1 ? "  缩略显示" : "")}";
		var scene = row.SceneSource == "画面均值" ? $"{row.SceneGroup} · 自动" : row.SceneGroup;
		label.Text = this.full ? description : $"{scene}   {row.Name}";
		ToolTip.SetTip(label, description);
	}

	byte[] RenderPixels(Frame frame, int plane, CancellationToken token)
	{
		var choice = this.ChoiceFor(frame);
		return PreviewPixels.Bgra(frame, 1, this.direct ? -1 : plane, this.direct ? 1 : this.gain, true, token,
			!frame.Gray && !this.direct && choice.Color, !frame.Gray && !this.direct && choice.Bayer, choice.Nearest, this.direct || !choice.Color);
	}

	async Task MoveFileAsync(int direction)
	{
		var index = this.current.FindIndex(r => r.Id == this.selected?.Id) + direction;
		if (index >= 0 && index < this.current.Count)
		{
			this.grid.SelectedItem = this.current[index];
			this.grid.ScrollIntoView(this.current[index], null);
		}
		else if (direction == 1 && (this.page + 1) * PageSize < this.count || direction == -1 && this.page > 0)
		{
			this.page += direction;
			this.selectOnPage = direction == 1 ? 0 : 1;
			await this.RefreshAsync(false);
		}
		if (this.full)
			this.canvas.Focus();
	}

	// A modeless viewer owns its frame buffers, controls, page, selection and cancellation lifetime.
	internal async Task OpenFullAsync()
	{
		if (this.full)
		{
			this.Close();
			return;
		}
		if (this.selected is not { } row || this.catalog is null)
			return;
		var viewer = new AnalysisWindow(null, settingsPath: this.settingsFolder)
		{
			full = true, catalog = this.catalog, draft = this.draft, preference = this.preference,
			filter = this.ActiveFilter, runId = this.runId, compareId = this.compareId, page = this.page,
			count = this.count, current = [ ..this.current ], selected = row, defectEntry = this.defectEntry,
			Width = 1380, Height = 850, MinWidth = 820, MinHeight = 560,
		};
		DragDrop.SetAllowDrop(viewer,false);
		this.Viewers.Add(viewer);
		viewer.Closed += (_, _) => this.Viewers.Remove(viewer);
		viewer.Get<Border>("Welcome").IsVisible = false;
		viewer.Get<Grid>("Panes").ColumnDefinitions = new("0,0,*");
		viewer.Get<Grid>("ResultsPane").IsVisible = false;
		var panel = viewer.Get<Grid>("ViewerGrid");
		panel.RowDefinitions = new("Auto,Auto,34,Auto,*,0");
		panel.ColumnDefinitions = new("*,370");
		Grid.SetRow(viewer.Get<WrapPanel>("ViewTools"), 1);
		Grid.SetColumnSpan(viewer.Get<WrapPanel>("ViewTools"), 2);
		Grid.SetRow(viewer.Get<Border>("ViewerSurface"), 2);
		Grid.SetRowSpan(viewer.Get<Border>("ViewerSurface"), 3);
		foreach (var (name, index) in new[] { ("FrameTools", 2), ("PixelInfo", 3), ("Details", 4) })
		{
			var element = viewer.Get<Control>(name);
			Grid.SetRow(element, index);
			Grid.SetColumn(element, 1);
		}
		viewer.Get<Button>("Full").Content = "关闭大图  Esc";
		viewer.Get<Border>("ImageBadge").IsVisible = false;
		foreach (var name in new[] { "PrevImage", "NextImage", "SaveBase", "SaveMarks" })
			viewer.Get<Button>(name).IsVisible = true;
		viewer.binding = true;
		viewer.grid.ItemsSource = viewer.current;
		viewer.grid.SelectedItem = row;
		viewer.binding = false;
		var position = (this.canvas.X, this.canvas.Y);
		var frame = this.frameIndex;
		viewer.Message("独立大图   ·   ← → 切换文件    F 下一处    M 标注    H 按住隐藏    C 彩色    D 解 Bayer    Esc 关闭");
		viewer.Show();
		await viewer.PreviewAsync(row, frame);
		if (viewer.selected == row && viewer.canvas.Data is not null)
		{
			viewer.canvas.Sync(this.canvas);
			viewer.canvas.Locate(position.X, position.Y);
			viewer.canvas.Focus();
		}
	}

	async Task ViewActionAsync(string action)
	{
		switch (action)
		{
			case "Actual": this.canvas.OneToOne(); break;
			case "PrevImage": await this.MoveFileAsync(-1); break;
			case "NextImage": await this.MoveFileAsync(1); break;
			case "Direct":
				this.direct = !this.direct;
				this.UpdateMarks();
				await this.RedrawAsync();
				break;
			case "LayerMenu":
				var dialog = new DeskDialog("标注图层", 550, 420);
				var checks = LayerNames.Select(name => new CheckBox { Content = name, Width = 143, IsChecked = this.preference.Layers.Contains(name) }).ToArray();
				var panel = new WrapPanel();
				foreach (var check in checks)
					panel.Children.Add(check);
				dialog.Body.Children.Add(panel);
				dialog.Body.Children.Add(DeskDialog.Hint("M 标注   ·   H 按住隐藏   ·   C 彩色   ·   D 解 Bayer   ·   F 下一处。外部截图中已写入的标记无法移除，请关联原图。"));
				dialog.Action("恢复默认", () => dialog.Close(2));
				dialog.Action("确定", () => dialog.Close(1), true);
				var answer = await dialog.ShowDialog<int>(this);
				if (answer == 0)
					return;
				this.preference = answer == 2 ? ViewerPreference.Defaults : this.preference with { Layers = checks.Where(c => c.IsChecked == true).Select(c => (string)c.Content!).ToArray() };
				this.SaveViewer();
				this.UpdateMarks();
				if (answer == 2)
					await this.RedrawAsync();
				break;
			case "SaveMarks": case "SaveBase":
				if (this.selected is not { } row || this.canvas.Data is not { } frame)
					return;
				var annotated = action == "SaveMarks";
				var name = $"{row.Id}-{this.frameIndex + 1}-{(annotated ? "marked" : "clean")}.png";
				var file = await this.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = name, DefaultExtension = "png" });
				if (file?.TryGetLocalPath() is { } path && this.canvas.Data == frame)
				{
					if (System.IO.File.Exists(path))
						throw new System.IO.IOException("请使用新文件名以保留原文件。");
					this.canvas.Export(path, annotated);
					this.Message("已导出当前显示底图  " + path);
				}
				break;
		}
		this.canvas.Focus();
	}
}
