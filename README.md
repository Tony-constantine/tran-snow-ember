# TranSnow Ember · 雪烬

> 雪覆之下，余烬未冷。复习不是重新点火，是吹开雪，让余烬复燃。

TranSnow 系列的第二个产品。TranSnow 解决"读不懂英文论文"（译），TranSnow Ember 解决"读懂的过程留不下来"（知）——一个本地优先的学习轨迹记录仪：你因何起疑、查了哪些网页、每页讲了什么、最后懂没懂，都被存成一条可以回放的路线。

## 定位一句话

**觉得有用就收录。遇到特别容易看懂的文章，点一下「复习优先」，下次搜这个知识点就先看它。**

## Windows 桌面原型

双击 [TranSnowEmber.exe](Windows/TranSnowEmber.exe) 打开雪烬。发布目录内的 EXE、DLL 和两个 JSON 文件须放在一起。本版本使用 Windows x64 和 .NET 8 Desktop Runtime。主窗口可最小化、最大化和调整大小。

![Windows 学习记录库主窗口](docs/Windows主窗口.png)

| 窗口 | 用途 |
| --- | --- |
| 记录库 | 按标题、标签或总结搜索。从列表或知识图谱选择记录，在右侧查看标题、标签、时间和总结，点「编辑」修改，有链接时可直接回到原文。 |
| 小卡片 | 在正在阅读的窗口旁核对网页标题和简短总结，点「保存学习足迹」即可收录。再次打开同一页会显示已保存记录。 |
| 悬浮球 | 拖到屏幕边缘，单击展开小卡。连接浏览器后显示页面的实际阅读百分比。系统快捷键 `Ctrl+Alt+J` 可唤出或收起小卡。 |

首次打开包含 29 条演示记录和 5 篇论文。未连接浏览器时，小卡提供一篇明确标为示例的文章。个人更改保存在当前 Windows 用户的 `%LOCALAPPDATA%\TranSnowEmber\records.json`。桌面版有独立记录库，旧 HTML 的浏览器本地数据仍由原浏览器保存。

要收录真实网页，可安装随项目提供的 [Edge / Chrome 浏览器伴侣](BrowserExtension/README.md)。在文章页点击扩展图标或按 `Alt+Shift+J`，原生小卡会收到页面标题、链接和简短描述。现阶段取网页描述或正文首段，Ollama 总结仍是后续功能。

## 项目文件

- [Desktop](Desktop/) 包含 C# / WPF 源码。使用 `dotnet build Desktop/TranSnowEmber.csproj -c Release` 构建，使用 `dotnet publish Desktop/TranSnowEmber.csproj -c Release --no-self-contained -o Windows` 更新发布目录。
- [Windows](Windows/) 包含可直接启动的桌面版。
- [BrowserExtension](BrowserExtension/) 包含可选浏览器伴侣与当前用户注册脚本。
- [旧版 HTML 交互稿](<TranSnow Ember - 学习记录库.html>) 保留早期方案的交互示例。产品的主入口是上方的 Windows 程序。

## 文档阅读顺序

代码索引覆盖 HTML 内的 JavaScript。修改内联脚本后，从项目根目录运行 `python .codegraph/refresh-html-index.py` 即可刷新。索引给出的行号与 HTML 对应。

1. 先读 `docs/项目决策与路线图.md` —— 已经定了什么、明确不做什么、分几期。
2. 再读 `docs/功能需求与必要性审查.md` —— 每条功能是什么、为什么必要、为什么被降级。

## 命名备忘

- Ember = 余烬。雪下余烬：学过的东西不该凉透，复习让它复燃；间隔复习就是定期拨一次火。
- 系列规则：TranSnow + 有典故的后缀。
- 落选名：TranKnow（音不喜）、Trace（无内涵）、TranTrace / SnowTrace（已被其他软件占用）、TranRecall（与竞品 Recall 撞名）。
