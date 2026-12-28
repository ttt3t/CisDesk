# CIS Desk 1.2

面向 CMOS 图像传感器工程师的离线 RAW、JPEG 和 PNG 批量分析工具。基于 [Carina Studio PixelViewer](https://github.com/carina-studio/PixelViewer/tree/53089512271e47edb408f5af312072e64bad4ac9) 开发，保留原版单图查看器，新增独立的批量分析工作台。

**[下载 Windows x64 便携版](https://github.com/ttt3t/CisDesk/releases/latest/download/CisDesk-win-x64.zip)** · [使用指南](CIS-Guide.md) · [测试与性能](CIS-Validation.md) · [单图 RAW 识别](RAW自动识别说明.md)

## 1.2 自动识别

拖入混合目录，选择“文件索引”。无需预先配置规则，程序逐张识别 RAW 尺寸、存储格式和有效位数，在同一分辨率内用全图原始 DN 均值判断 Dark / Light。饱和率独立显示。未知 CFA 的图像可直接预览灰度。

点击“自动识别”可调整项目常用分辨率与各组的亮暗分界。文件索引可直接导出 `recognition.csv`。低置信度结果需复核，正式检测仍需确认布局和测量条件。

## 文件筛选与复核

- 文件名、分辨率、场景、扩展名、R/G 和结论现在排在最前面。列头与表下分类联动，支持跨页选择、排序和按命中范围导出。
- 拖入混合目录后，在“分组确认”里分别核对 RAW 布局和场景。自动执行需要单独授权，暗场与普通图像不混入亮场 R/G。
- 在大图中按 **M** 切换标注，按住 **H** 临时查看底图，按 **C** 切换彩色，按 **D** 切换解 Bayer。支持像素直看和分开导出底图、标注图。

首次打开 1.0 或 1.1 项目会在项目的 `backups` 目录中备份数据库再升级。请勿用旧版写入升级后的库。

## 快速体验

解压整个 ZIP，运行 `CisDesk.exe`，点击“体验示例”。工作台会扫描 9 个合成文件并执行两组检测。选中 A2.raw，打开“差异”并勾选 A/B，可以看到第 62 列在亮差阈值从 40 DN 调至 56 DN 后消失。

- 支持 RAW8、MIPI RAW10/12、16 位容器中的 10/12/14/16 位数据，含大小端、位对齐、行填充和多帧。
- 按 Bayer 相位计算点缺陷、坏行、坏列、连通簇、通道统计和区域色比。点击异常数字定位到原图坐标。
- 使用 SQLite 保存历史版本和人工复核，支持中断恢复、仅重判、A/B 差异和 CSV、标注图导出。
- 单图查看可运行 `PixelViewer.exe`。批量测量前请确认 RAW 模板、原点 CFA 和场景。示例阈值仅用于回归验证。

## 构建与测试

在 Windows x64 安装 .NET 11 SDK，打开 PowerShell，在仓库根目录运行 `.\Build-CisDesk.ps1`。脚本按锁定版本恢复依赖，运行单元与界面测试，并输出到 `AppPackages/CisDesk-win-x64`。

## 许可与来源

本项目采用 [MIT 许可证](LICENSE.md)，保留 Carina Studio 的版权声明。[上游项目说明](README.upstream.md) 中的版本与下载链接属于上游。第三方依赖及资源遵循各自许可。

