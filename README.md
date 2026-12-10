# TranSnow Ember · 雪烬

> 雪覆之下，余烬未冷。复习不是重新点火，是吹开雪，让余烬复燃。

TranSnow 系列的第二个产品。TranSnow 解决"读不懂英文论文"（译），TranSnow Ember 解决"读懂的过程留不下来"（知）——一个本地优先的学习轨迹记录仪：你因何起疑、查了哪些网页、每页讲了什么、最后懂没懂，都被存成一条可以回放的路线。

## 定位一句话

**觉得有用就收录。遇到特别容易看懂的文章，点一下「复习优先」，下次搜这个知识点就先看它。**

## Windows 桌面版

当前源码使用 WPF、.NET 10 LTS 和 Microsoft.Data.Sqlite。构建后，打开发布目录中的 `TranSnowEmber.exe`。自包含的 Windows x64 发布目录带有桌面运行时和 SQLite，复制或解压时保留完整目录。

| 窗口 | 用途 |
| --- | --- |
| 记录库 | 搜索、筛选、录入和编辑学习记录。在列表或图谱中选择资料，可在页内或弹窗中阅读详情。有有效网页链接时可打开原文。 |
| 小卡片 | 展示已收录资料的标题、来源和摘要，可直接打开记录库中的对应记录。 |
| 悬浮球 | 与记录库同时显示。点击或按 `Ctrl+Alt+J` 收录当前资料。多来源难以区分时可选择目标，识别受限时可粘贴。 |

首次运行可以创建空库、导入桌面原型的 `records.json`、恢复备份或载入演示记录。默认数据库为程序旁的 `Data/ember.db`，另选工作区时在程序旁保存 `machine.json`。侧栏「数据与设置」支持导出备份、校验并恢复到新工作区，以及切换到已有资料库。备份默认从当前工作区选择保存位置，临时文件随导出位置存放。桌面原型 JSON 一般位于 `%LOCALAPPDATA%\TranSnowEmber\records.json`。旧 HTML 的历史数据仍在原浏览器中。

切换到要收录的标签页后，悬浮球会识别当前页面并匹配知识点。点击悬浮球或按 `Ctrl+Alt+J` 收录，无法可靠匹配时可选择或创建知识点。仅取得链接时可尝试补读公开网页正文，包括微信公众号公开文章。侧栏「知识点」旁的 `+` 可新增知识点，进入知识点页面可改名。知识点索引支持导入 TXT，默认用文件名命名知识点。在「数据与设置」选择 Ollama 模型后，收录的原文会在本机异步生成「内容总结」，可以从资料详情编辑。关闭主窗口后应用留在 Windows 通知区域，通过托盘菜单「退出雪烬」结束。 [收录和识别规则](docs/desktop-development/06-桌面悬浮球收录.md)

### 构建与发布

发布前在 `Desktop/TranSnowEmber.csproj` 更新 `Version`，再从项目根目录运行以下命令。脚本使用仓库内的 NuGet 缓存和临时目录。缓存齐全时可加 `-Offline` 离线发布。

```powershell
.\scripts\publish-windows.ps1
```

| 项目目录 | 内容 |
| --- | --- |
| `artifacts/publish/v1.0.4/` | 可直接运行的当前桌面版。各版默认资料库位于各自的 `Data/`。 |
| `artifacts/releases/` | 按版本保存 Windows x64 发布 ZIP 和 SHA-256 校验文件。 |
| `artifacts/previews/` | Windows 和 HTML 界面预览。 |
| `artifacts/.work/` | 本地依赖、构建临时文件和验收存档。 |

## 项目文件

- [Desktop](Desktop/) 包含 C# / WPF 和 SQLite 源码。
- [Windows](Windows/) 保留旧 .NET 8 桌面原型。
- [BrowserExtension](BrowserExtension/) 保留旧版浏览器伴侣源码。
- [紧凑版 HTML 交互稿](<TranSnow Ember - 学习记录库-apple.html>) 是当前桌面布局的参考。
- [桌面开发资料](docs/desktop-development/) 记录数据契约、导入及备份格式、平台依赖与验收矩阵。

## 文档阅读顺序

代码索引覆盖 HTML 内的 JavaScript。修改内联脚本后，从项目根目录运行 `python .codegraph/refresh-html-index.py` 即可刷新。索引给出的行号与 HTML 对应。

1. 先读 `docs/项目决策与路线图.md` —— 已经定了什么、明确不做什么、分几期。
2. 再读 `docs/功能需求与必要性审查.md` —— 每条功能是什么、为什么必要、为什么被降级。

## 命名备忘

- Ember = 余烬。雪下余烬：学过的东西不该凉透，复习让它复燃；间隔复习就是定期拨一次火。
- 系列规则：TranSnow + 有典故的后缀。
- 落选名：TranKnow（音不喜）、Trace（无内涵）、TranTrace / SnowTrace（已被其他软件占用）、TranRecall（与竞品 Recall 撞名）。
