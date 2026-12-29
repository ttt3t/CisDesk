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
	Control Add(Panel? parent, string key, string title, string kind = "number", int width = 149, string[]? options = null)
	{
		Control control;
		if (options is not null)
		{
			this.choices[key] = options.Select(o=>o.Split('|')[0]).ToArray();
			var combo = Choice(options.Select(o=>o.Split('|')[^1]).ToArray());
			combo.SelectionChanged += (_,_) => this.Changed(key);
			control = combo;
		}
		else if (kind == "bool")
		{
			var toggle = new CheckBox { Content = title, Width = width, Margin = new(0,14,8,4) };
			toggle.IsCheckedChanged += (_,_) => this.Changed(key);
			control = toggle;
		}
		else
		{
			var box = new TextBox
			{
				TextAlignment = kind is "int" or "number" or "optional" or "limit" or "percent" ? TextAlignment.Right : TextAlignment.Left,
				PlaceholderText = kind switch { "array" when key.EndsWith("ByChannel") => "R,Gr,Gb,B 或留空", "array" => "x,y,w,h 或留空", "optional" or "limit" => "不限", "rects" => "例如 [[4,4,8,8]]", _ => "" },
			};
			box.GotFocus += (_,_) => { this.lastFocus[key] = box.Text ?? ""; box.SelectAll(); };
			box.PropertyChanged += (_,e) => { if (e.Property == TextBox.TextProperty) this.Changed(key); };
			control = box;
		}
		control.Name = key;
		this.inputs.Add(key,control);
		this.kinds.Add(key,kind);
		this.captions.Add(key,title);
		if (parent is not null)
			parent.Children.Add(kind == "bool" ? control : Field(title,control,width));
		return control;
	}

	string Value(string key) => this.inputs[key] switch
	{
		TextBox box => box.Text?.Trim() ?? "",
		CheckBox check => check.IsChecked == true ? "true" : "false",
		ComboBox combo => this.choices[key].ElementAtOrDefault(combo.SelectedIndex) ?? "",
		_ => throw new InvalidOperationException(),
	};

	void Set(string key, string value)
	{
		switch (this.inputs[key])
		{
			case TextBox box: box.Text = value; break;
			case CheckBox check: check.IsChecked = value == "true"; break;
			case ComboBox combo: combo.SelectedIndex = Array.IndexOf(this.choices[key],value); break;
		}
	}

	void Changed(string key)
	{
		if (this.syncing)
			return;
		if (key.StartsWith("layout."))
			this.dirtyLayout = true;
		else
		{
			var name = key.Split('.');
			this.changed.Add(name[0] == "tests" ? name[1] : "image");
			if (key.StartsWith("tests.badLine.") && this.Value("tests.badLine.candidateSource") == "points"
				&& !key.EndsWith("candidateSource") && !key.Contains(".detection.line.") && !key.Contains(".detection.column.")
				&& !key.Contains(".limits.") && !key.EndsWith(".mode"))
			{
				this.syncing = true;
				foreach (var target in this.inputs.Keys.Where(k => k.StartsWith("tests.badLine.") && k != key &&
					!k.Contains(".detection.line.") && !k.Contains(".detection.column.") && !k.EndsWith(".mode") && !k.Contains(".limits.")))
				{
					var source = target.Replace("badLine","badPixel");
					if (this.inputs.ContainsKey(source))
						this.Set(target,this.Value(source));
				}
				this.Set("tests.badLine.candidateSource","independent");
				this.syncing = false;
				this.Feedback("已复制坏点候选条件，坏线已转为独立生成。");
			}
		}
		this.Refresh();
	}

	void Populate(JsonObject root, bool layout)
	{
		this.syncing = true;
		foreach (var (key,control) in this.inputs)
		{
			if (key.StartsWith("layout.") != layout)
				continue;
			var node = key.Split('.').Aggregate((JsonNode?)root,(p,k) => p?[k]);
			var text = this.kinds[key] switch
			{
				"black" => node?["dn"] is JsonArray array ? string.Join(",",array.Select(n=>n!.ToString()).Distinct().Count()==1
					? new[] {array[0]!.ToString()} : array.Select(n=>n!.ToString())) : "跟随",
				"array" or "levels" => node?.ToJsonString().Trim('[',']') ?? "",
				"percent" => node is null ? "" : (node.GetValue<decimal>()*100).ToString("0.########", CultureInfo.InvariantCulture),
				"bool" => node?.GetValue<bool>() == true ? "true" : "false",
				_ => node?.ToString() ?? "",
			};
			this.Set(key,text);
			control.ClearValue(TextBox.BorderBrushProperty);
		}
		this.syncing = false;
	}

	static int[] Levels(string text)
	{
		var tokens = text.Split([ ',', '，', ' ', '\t' ],StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length is not (1 or 4))
			throw new FormatException("请填一个值或 R、Gr、Gb、B 四个整数");
		var levels = tokens.Select(v=>int.Parse(v,CultureInfo.InvariantCulture)).ToArray();
		if (levels.Any(n=>n < 0 || n > 65534))
			throw new FormatException("黑电平范围为 0 至白电平以下");
		return levels.Length == 1 ? Enumerable.Repeat(levels[0],4).ToArray() : levels;
	}

	void ApplyFields(JsonObject root, bool layout)
	{
		foreach (var (key,control) in this.inputs)
		{
			if (key.StartsWith("layout.") != layout)
				continue;
			var parts = key.Split('.');
			var node = parts[..^1].Aggregate((JsonNode)root,(p,k)=>p[k]!);
			var text = this.Value(key);
			var kind = this.kinds[key];
			try
			{
				control.ClearValue(TextBox.BorderBrushProperty);
				node[parts[^1]] = kind switch
				{
					"black" => JsonSerializer.SerializeToNode(text == "跟随" ? new BlackSetting() : new BlackSetting("override",Levels(text)),Recipe.Json),
					"levels" => JsonSerializer.SerializeToNode(Levels(text)),
					"array" => text == "" ? null : JsonNode.Parse("[" + text.Replace('，',',') + "]"),
					"rects" => JsonNode.Parse(text == "" ? "[]" : text),
					"bool" => JsonValue.Create(text == "true"),
					"percent" => JsonValue.Create(decimal.Parse(text,CultureInfo.InvariantCulture)/100),
					"optional" or "limit" when text == "" => null,
					"int" or "limit" => JsonValue.Create(int.Parse(text,CultureInfo.InvariantCulture)),
					"number" or "optional" => JsonValue.Create(double.Parse(text,CultureInfo.InvariantCulture)),
					_ => JsonValue.Create(text),
				};
			}
			catch (Exception ex) when (ex is FormatException or OverflowException or JsonException or ArgumentException)
			{
				if (control is TextBox box)
					box.BorderBrush = Brushes.IndianRed;
				throw new FormatException($"{this.captions[key]} · {ex.Message}",ex);
			}
		}
	}

	void BuildLayout()
	{
		var panel = this.Get<WrapPanel>("LayoutFields");
		void FieldFor(string name, string caption, string kind="int", string[]? select=null) =>
			this.Add(panel,"layout."+name,caption,kind,146,select);
		FieldFor("format","打包 / 容器","text",[ "RAW8","MIPI_RAW10","MIPI_RAW12","RAW16" ]);
		FieldFor("cfaAtFileOrigin","文件原点 CFA","text",[ "UNKNOWN|待确认 · 灰度","RGGB","GRBG","GBRG","BGGR" ]);
		FieldFor("width","宽度 · px");
		FieldFor("height","高度 · px");
		FieldFor("effectiveBits","有效位 · bit","int",[ "8","10","12","14","16" ]);
		FieldFor("rowStrideBytes","行跨度 · B");
		FieldFor("frameCount","帧数 · 0 自动");
		FieldFor("whiteLevelDn","白电平 · DN");
		this.Add(panel,"layout.blackLevelDn","默认黑电平 · R, Gr, Gb, B","levels",225);
		this.Add(panel,"layout.activeRectXYWH","物理有效区 · x,y,w,h","array",220);
		FieldFor("fileHeaderBytes","文件头 · B");
		FieldFor("frameGapBytes","帧间隔 · B");
		FieldFor("fileTrailerBytes","文件尾 · B");
		FieldFor("bigEndian","大端 BE","bool");
		FieldFor("leftAligned","左对齐 MSB","bool");
	}

	void BuildTests()
	{
		var overview = this.Get<StackPanel>("Overview");
		void Row(int index, params Control[] cells)
		{
			var grid = new Grid { ColumnDefinitions = new("116,100,105,68,*,142"), ColumnSpacing = 4, MinHeight = 32,
				Background = Brush.Parse(index < 0 ? "#E9EFF8" : index%2 == 0 ? "#F5F8FC" : "#FFFFFF") };
			for (var i=0; i<cells.Length; ++i)
			{
				var c = cells[i];
				c.VerticalAlignment = VerticalAlignment.Center;
				if (c is TextBlock t)
				{
					t.Margin = new(5,0);
					t.TextTrimming = TextTrimming.CharacterEllipsis;
				}
				Grid.SetColumn(c,i);
				grid.Children.Add(c);
			}
			overview.Children.Add(grid);
		}
		Row(-1,new[] {"测试项","工作模式","黑电平 DN","恢复","本图有效值","当前帧试算"}.Select(t=>new TextBlock {Text=t,FontWeight=FontWeight.SemiBold}).ToArray());
		foreach (var id in TestSuite.Ids)
		{
			var index = Array.IndexOf(TestSuite.Ids,id);
			var tab = new Button { Name="Select."+id, Content=TestSuite.Titles[index], Padding=new(4,2), HorizontalAlignment=HorizontalAlignment.Stretch };
			tab.Click += (_,_)=>this.SelectTest(id);
			this.tabs[id] = tab;
			var mode = this.Add(null,"tests."+id+".mode","工作模式","text",options:[ "off|关闭","statistics|只统计","judge|参与判定" ]);
			Control black = id=="cluster" ? new TextBlock {Text="采用点掩膜"} : this.Add(null,$"tests.{id}.black",TestSuite.Titles[index]+" 黑电平","black");
			var follow = new Button { Content="恢复跟随", Padding=new(3,2), Name="Follow."+id, IsVisible=id!="cluster" };
			follow.Click += (_,_)=>this.Set($"tests.{id}.black","跟随");
			var effective = new TextBlock();
			var value = new TextBlock { Foreground=Brush.Parse("#155396") };
			this.effective.Add(id,effective);
			this.values.Add(id,value);
			Row(index,tab,mode,black,follow,effective,value);
		}
		foreach (var id in TestSuite.Ids.Append("image"))
		{
			var page = new StackPanel { Spacing=4, IsVisible=false };
			this.pages.Add(id,page);
			this.Get<StackPanel>("TestFields").Children.Add(page);
			var prefix = id=="image" ? "image." : $"tests.{id}.";
			var panel = new WrapPanel();
			page.Children.Add(Hint("测量条件   ·   改动后按依赖重新测量"));
			page.Children.Add(panel);
			void Add(string key,string caption,string kind="number",int width=149,string[]? options=null) =>
				this.Add(panel,prefix+key,caption,kind,width,options);
			if (id is not ("image" or "cluster"))
			{
				Add("roi","ROI · x,y,w,h","array",185);
				Add("borderPx","边缘排除 · px","int",114);
				Add("clipBlack","扣黑后截零","bool",112);
				Add("excludeSaturated","排除饱和像素","bool",123);
				Add("masks","排除矩形数组","rects",202);
			}
			if (id is "ratio" or "colorShading" or "statistics")
				Add("exclusion","剔除掩膜","text",155,[ "none|不剔除","points|原始点候选 P","pointsAfterLineRemoval|剔线后坏点 Q","lines|坏线区域" ]);
			if (id is "ratio" or "colorShading")
			{
				Add("minimumSignal","最低绿色信号 · DN");
				Add("green","绿色合并","text",172,[ "average|Gr、Gb 均值平均","weighted|按有效数加权" ]);
			}
			if (id == "colorShading")
			{
				Add("centerFraction","中心宽高 · %","percent",119);
				Add("cornerFraction","四角宽高 · %","percent",119);
				Add("insetPx","内缩 · px","int",103);
				Add("grid","网格","int",103,[ "0|无","3|3 × 3","5|5 × 5" ]);
			}
			if (id == "statistics")
			{
				Add("channel","统计通道","text",130,[ "All","R","Gr","Gb","B" ]);
				this.Add(panel,"regions","自定义区域数组","rects",200);
			}
			if (id == "image")
			{
				Add("screen","均匀图像筛查","bool");
				Add("includePartialAlpha","含半透明像素","bool");
				Add("differencePercent","满量程差 · %","optional");
				Add("edgeLimitPercent","邻域极差上限 · %","optional");
			}
			if (id == "badLine")
				Add("candidateSource","线候选来源","text",178,[ "independent|独立生成线候选","points|沿用坏点候选" ]);
			if (id is "badPixel" or "badLine" or "image")
			{
				Add("detection.brightDn","亮差 ≥ DN");
				Add("detection.darkDn","暗差 ≥ DN");
				Add("detection.neighborRadiusInPhasePlane","同相位半径","int");
				Add("detection.minNeighbors","最少邻居数","int");
				Add("detection.minValidFraction","最低有效比例 · %","percent");
				if (id != "image")
				{
					Add("detection.hotDn","暗场热点 ≥ DN","optional");
					Add("detection.relativeEnabled","相对差","bool",96);
					Add("detection.relativeFraction","相对差 · %","percent",103);
					Add("detection.relativeFloor","相对差下限 DN");
					Add("detection.excludeSaturatedReferences","排除饱和邻居","bool");
					Add("detection.brightByChannel","四通道亮差","array");
					Add("detection.darkByChannel","四通道暗差","array");
				}
			}
			if (id is "badLine" or "image")
			{
				foreach (var axis in id == "image" ? new[] {"line"} : new[] {"line","column"})
				{
					var name = axis == "column" ? "列" : id=="image" ? "行列" : "行";
					var path = "detection."+axis+".";
					Add(path+"enabled",name+"检测","bool",82);
					Add(path+"minCoverage",name+"覆盖 ≥ %","percent",107);
					Add(path+"minRunPx",name+"连续 ≥ px","int",111);
					Add(path+"minValidPx",name+"有效 ≥ px","int",112);
					Add(path+"samePolarity",name+"同极性","bool",95);
					Add(path+"removeLineCandidates","剔除坏"+name+"点","bool",115);
				}
			}
			if (id=="cluster")
			{
				Add("input","采用掩膜","text",167,[ "pointsAfterLineRemoval|剔线后坏点 Q","points|原始点候选 P" ]);
				Add("detection.cluster.connectivity","连通性","int",100,[ "4","8" ]);
				Add("detection.cluster.minAreaPx","最小面积 · px","int");
				Add("detection.cluster.splitPolarity","按极性分簇","bool");
			}
			page.Children.Add(Hint("判退规格   ·   仅改限值可重判，空值不启用"));
			panel = new WrapPanel();
			page.Children.Add(panel);
			if (id == "badPixel")
			{
				Add("limits.candidateCountMax","原始候选 ≤","limit");
				Add("limits.badCountMax","剔线后坏点 ≤","limit");
				Add("limits.isolatedCountMax","孤立点 ≤","limit");
			}
			if (id is "badLine" or "image")
			{
				Add("limits.rowCountMax","坏行 ≤","limit");
				Add("limits.columnCountMax","坏列 ≤","limit");
				Add("limits.lineCountMax","坏线合计 ≤","limit");
			}
			if (id=="cluster")
			{
				Add("limits.clusterCountMax","簇数 ≤","limit");
				Add("limits.maxAreaPx","最大簇面积 ≤","limit");
			}
			if (id=="image")
				Add("limits.badCountMax","图像异常点 ≤","limit");
			if (id is "ratio" or "colorShading" or "statistics" or "image")
			{
				var fields = id is "statistics" or "image" ? new[] {"mean","sdv"} : id=="ratio" ? new[] {"rg","bg","grGb"} : new[] {"rg","bg"};
				foreach (var metric in fields)
				{
					var title = metric switch { "mean"=>"Mean", "sdv"=>"SDV", "rg"=>id=="ratio"?"R/G":"CS_RG", "bg"=>id=="ratio"?"B/G":"CS_BG", _=>"Gr/Gb" };
					Add("limits."+metric+"Min",title+" ≥","optional",112);
					Add("limits."+metric+"Max",title+" ≤","optional",112);
				}
				if (id is "statistics" or "image")
					Add("limits.saturationMax","饱和比例 ≤ 0～1","optional");
			}
		}
	}
}
