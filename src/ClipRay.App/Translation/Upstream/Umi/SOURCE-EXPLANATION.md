# Umi-OCR GapTree 布局算法

首次引入用途：ClipRay 的截图与实时原位翻译需要在 OCR 之后保留物理行和多列边界，避免文件列表、日期列及水平控件被合并为正文段落。复用 Umi-OCR 已使用的完整 GapTree 几何算法，替代本轮初版 `TextSceneTopology` 中自行推测基线、行内距离和共享列对齐的规则。

来源：https://github.com/hiroi-sora/Umi-OCR

固定提交：`83173efc4f4453b41223ea96d63d44534bf0505c`。

原文件：`UmiOCR-data/py_src/ocr/tbpu/parser_tools/gap_tree.py` 第 9–330 行。

源码链接：https://github.com/hiroi-sora/Umi-OCR/blob/83173efc4f4453b41223ea96d63d44534bf0505c/UmiOCR-data/py_src/ocr/tbpu/parser_tools/gap_tree.py#L9-L330

原文件 Git blob 原始字节 SHA256：`b4539c26e50f066d1ffd0bb2e1f69ee0991f75bc7460e9c80adfef012b511a83`，14925 bytes。直接读取固定提交的 Git 对象计算，没有经过文本解码或行尾转换。MIT 版权与许可原文在本目录 `LICENSE.txt`，作者 `hiroi-sora`。

## 忠实移植的主体

`GapTree.cs` 是确定性的 C# 移植，保留原始步骤与判定：

1. `_get_units`：绑定原始索引，稳定地按顶部排序，获取页面左右边缘。
2. `_get_cuts_rows` 和 `update_gaps`：按最顶部块的底边归入水平重叠行；逐行对空白间隙取交集，记录持续的竖切线及其开始、结束行号。
3. `_get_layout_tree`：由切线生成各行间隙；延续或终止布局节点；将当前块放入对应两条间隙之间；根据上方最近且包含右边界的已完成节点建立父子关系。
4. `_preorder_traversal` 和 `_get_text_blocks`：按左到右的子节点前序遍历产生阅读顺序。保留原节点右边界减 2、0.0001 比较容差及页面外扩 1 的判定。

Python 的稳定排序由 LINQ 稳定排序对应；元组和动态字典改为有类型的 `Unit`、`Gap`、`Node`。原实现的调试中间状态改为返回只读的 `OrderedIndices`、`Rows`、`Cuts` 和 `Nodes`；均引用输入索引，不改写原框。新增空输入返回和有限正尺寸检查，避免把调用边界错误混入算法。没有增加新的分列阈值或改用另一套算法。

## ClipRay 适配与边界

上游实际调用者 `parser_multi_para.py` 第 24–33 行先运行行预处理，再运行 GapTree，最后按每个节点运行段落解析。原 `box` 始终保留，临时 `normalized_bbox` 在完成后删除。ClipRay 目前输入屏幕局部坐标中的水平 OCR 框，直接交给 GapTree；未移植全页中位角旋转，也未引入 Python、Qt 或 OCR 插件运行时。

`TextSceneTopology` 按 GapTree 的行带与列节点交集生成显示候选，不再使用旧 `SameBaseline`、`PartitionRow`、`SharedColumns` 和 `Aligned` 推断。多列本身不是列表证据：还需重复分类字段、数字数据列或已确认的重复图标，才建立独立行容器；只框名称列时，重复图标也能独立提供行边界。没有这些证据的双栏正文仍在各自 GapTree 节点内合段，子块拆分也保留节点身份，不跨列合段。单个三列及以上水平带可成为水平控件场景；这是 ClipRay 的显示策略，不是声称 GapTree 识别了文件名或控件语义。相邻列节点之间的空白只用于分配译文可用宽度，垂直范围保留上游行带，原始 OCR 框和识别证据在 source slots 中独立快照保留。

文件名、混合语言和其他文本项继续进入翻译；同一行列位置单独生成容器，不跨行拼成段落。此前经过像素确认的重复彩色图标保护保留，列邻居由 GapTree 节点关系提供，不根据识别出的字符猜图标。

GapTree 节点是列区块，行是垂直重叠带，都不等于真实 UI 控件或语义段落。单列正文继续由现有段落逻辑处理。`ParagraphParse` 会依据对齐和行间距合段，不识别文件名、按钮或列表标记，因此本次没有移植。独立检测碎片之间的空白可能形成单独节点，混合方向、倾斜页面及完整语义单元识别不由此算法保证。

本次只复用纯布局源码与 MIT 许可，没有复制上游应用、插件、网络服务、模型下载、任务调度或第三方依赖。相关测试位于 `tests/ClipRay.App.Tests/GapTreeTests.cs`，既有 `TextSceneTopologyTests` 继续检验文件列表、混合语言、不可变来源和图标保护。
