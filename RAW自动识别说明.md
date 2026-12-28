# PixelViewer RAW 自动识别版

基于 [Carina Studio PixelViewer 2026.2 开发版](https://github.com/carina-studio/PixelViewer/tree/53089512271e47edb408f5af312072e64bad4ac9) 修改，保留原项目的 [MIT 许可证](LICENSE.md)。本地构建面向 Windows x64。

## 打开图像

1. 解压便携包，双击 `PixelViewer.exe`。保留同目录的 DLL 和运行时文件。首次运行如询问是否导入旧版数据，想用默认设置可选“否”。
2. 将单帧 `.raw` 文件拖进窗口。默认配置会在后台识别并应用首选参数。原有的文件头识别优先，对已选自定义配置或恢复的会话保留原设置。
3. 在右侧“绘制参数”顶部展开“RAW 自动识别”。标题显示首选估计，展开后可查看建议行步距和最多五组候选。点击候选会重新应用该组参数，黑色值设为 0，白色值设为该位数的上限。实际参数以“格式”“尺寸”和图层设置为准。
4. 如需关闭自动识别，在选项的“图像尺寸评估”中关闭“打开文件后评估”。这也会关闭原有的打开文件时尺寸评估。

## 怎么看结果

例如 `1920 × 1080 · 10/16 LE` 表示每个像素存为 16 位小端整数，建议将低 10 位作为有效数据。每行 3840 字节，一帧 4,147,200 字节，默认白色值 1023。格式框显示“Bayer 排列 (16 位)”是正常的。高位对齐时还会显示 `MSB`。

| 面板标记 | 含义 |
| --- | --- |
| LE / BE | 小端 / 大端。MIPI 的顺序沿用 PixelViewer 的定义，常规高 8 位在前的 MIPI 对应 BE。 |
| MIPI10 / 12 / 14 | 每组先存每像素的一个字节，再存组内各像素的其余位。 |
| Packed10 / 12 / 14 | 每行像素位连续排列，行首从字节边界开始。 |
| 样本占用位数 | 16 位容器中采到的最高有效位位置。暗场未触及满量程时，这个值可能小于建议位数。 |

- 无文件头的数据可能有多种解释。程序先按字节数列举尺寸和存储方式，再比较隔两行、隔两列的像素差，结合常见比例和文件名排序。尺寸提示需与文件长度相容，例如 `RGGB_1920x1080_RAW10_LE.raw`。位数按常见的 10、12、14、16 位推测。小于等于 64 MiB 的疑似 16 位数据会分块检查整帧，更大的文件取开头、中间和结尾。
- 支持 `.raw`、`.raw8`、`.raw10`、`.raw12`、`.raw14`、`.raw16`、`.raw10p`、`.raw12p`、`.raw14p`、`.bayer` 及四种标准 Bayer 排列扩展名。文件名含 `mono` 或 `gray` 的 8/16 位容器按灰度显示。
- 文件名明确标记 `RGGB`、`BGGR`、`GRBG` 或 `GBRG` 时会设置 2×2 Bayer 排列。没有标记时沿用当前排列，偏色时请在“格式”中核对。单色图可手动选择 L8 或 L16。
- 默认假设单帧从第一个字节开始。文件名给出宽高时，可以识别常见对齐造成的行尾填充。全黑、纯噪声、未标注的填充、自定义文件头和单文件多帧都可能使估算失准。可手动改数据偏移、尺寸、行步距、字节序和有效位数。识别过程不会改写原图。

## 从源码构建

项目使用 .NET 11 SDK。可在源码根目录执行以下命令。已打包的程序自带运行时。

```powershell
dotnet test PixelViewer.Test/PixelViewer.Test.csproj -c Release -r win-x64 -p:RuntimeIdentifiers=win-x64
dotnet publish PixelViewer/PixelViewer.csproj -c Release -r win-x64 -p:RuntimeIdentifiers=win-x64 --self-contained true -p:PublishTrimmed=false -o AppPackages/PixelViewer-RAW-win-x64
```

识别算法在 `PixelViewer/Media/RawImageDetection.cs`，打开和应用参数的逻辑在 `PixelViewer/ViewModels/Session.cs`，面板在 `PixelViewer/Controls/SessionControl.axaml`。

