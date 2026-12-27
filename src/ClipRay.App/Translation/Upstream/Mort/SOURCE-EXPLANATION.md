# MORT 取色与译文区域分配模块

来源：https://github.com/kmonkeyhead/MORT

固定提交：`e8adc8c82168b4875c91b0ed6a38f1fca4e3634f`。原文件：`MORT/Service/Overlay/OverlayColorAnalyzer.cs`。

原始文件 SHA256：`a02d332a1e8d18a40b7274209d11263cc69a937e05e108c20caca997edcbaea9`。根 MIT LICENSE 原样保存在本目录及 `licenses/mort-MIT.txt`。

算法主体保留，仅增加来源注释、调整 namespace；没有引入上游应用、native 子项目、更新器、网络或包管理器。`MortSourceColorAdapter` 将区域像素转成紧密 BGRA，再把真实词框交给算法；`SourceVisualStyleEstimator.Estimate` 使用有效的非回退前景色。原有多色 span 分析仍按各自词框独立执行。

该模块只估计区域主色及背景，不恢复任意字体，也不保证所有复杂背景均能安全擦字。低对比回退不覆盖已观察到的源颜色。

## 译文区域碰撞分区

`OverlayViewPartitioner.cs` 复用同一固定提交 `e8adc8c82168b4875c91b0ed6a38f1fca4e3634f` 中 `MORT/TransFormOver.cs` 第 784–906 行的 `ResolveBlockCollisions`、`SplitVertically`、`SplitHorizontally`、`GetWeightedBoundary` 和 `GetAreaLoss`。

源码链接：https://github.com/kmonkeyhead/MORT/blob/e8adc8c82168b4875c91b0ed6a38f1fca4e3634f/MORT/TransFormOver.cs#L784-L906

该原文件的 Git blob 原始字节 SHA256：`9725e4c99a64bcf8065d5dd1e31d863ce7a93657b18fba9878a8aae5be538df7`。该摘要直接对 `git show <commit>:MORT/TransFormOver.cs` 的原始 stdout bytes 计算，未经过文本解码或行尾转换；原文件大小 100206 bytes。

保留原始最大交叠优先、标题优先、按矩形面积加权切割、横向与纵向方案比较面积损失，以及原有迭代上限。适配仅将 `OverlayRenderBlock` 缩为持有 `ViewRect` 和 `IsHeading` 的内部 `Block`，以 `IsHeading` 代替 `TransData.TitleData`；增加不修改输入的 `Resolve(IReadOnlyList<Rectangle> bounds, IReadOnlyList<bool> headings)` 接口，检查 null、数量一致和非负尺寸。零尺寸输入允许保留，输出保持输入顺序和数量，碰撞分配允许将译文视区缩至零。

本模块只分配译文目标布局空间，不能用于切割或回写 OCR 源区、擦除范围或文字像素掩膜；图标、未翻译原文等不可侵占障碍由调用方处理。仅依赖 `System.Drawing.Rectangle`、基础集合和 `Math`，没有引入上游 UI、网络、配置管理或应用生命周期。

上述源码仍依照 MORT 的 MIT 许可证复用，保留作者版权与许可文本；本目录 `LICENSE.txt` 及 `licenses/mort-MIT.txt` 同样覆盖本次提取。
