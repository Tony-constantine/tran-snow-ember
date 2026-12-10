# 雪烬浏览器伴侣

此目录记录旧版浏览器伴侣的安装和交互。当前桌面发行版使用 [悬浮球收录](../docs/desktop-development/06-桌面悬浮球收录.md)。

在 Edge 或 Chrome 中点雪烬图标，或按 `Alt+Shift+J`，Windows 软件会打开当前网页的收录小卡。核对标题与总结，点「收录网页」写入本地记录库。悬浮球可以显示当前页面的阅读位置。

## 安装

1. 打开桌面版并完成工作区设置。在项目或发布目录运行 `powershell -NoProfile -ExecutionPolicy Bypass -File .\BrowserExtension\setup.ps1`。脚本优先使用 `BrowserExtension` 同级的 EXE，其次使用项目下 `artifacts\publish\win-x64\TranSnowEmber.exe`。其他位置可以传入 `-AppPath 'Q:\应用\雪烬\TranSnowEmber.exe'`。脚本将宿主清单写入 EXE 同级的 `NativeMessaging\cn.transnow.ember.json`，并为当前 Windows 用户的 Edge 和 Chrome 登记这个路径。移动程序或从旧版升级后，重新运行脚本即可更新注册路径。
2. 打开 Edge 的 `edge://extensions` 或 Chrome 的 `chrome://extensions`，启用开发人员模式，选择「加载解压缩的扩展」，打开本目录。将图标固定到工具栏。
3. 打开普通 HTTPS 文章，点击雪烬图标。小卡应显示该页标题。保存后回到文章上下滚动，观察悬浮球里的百分比。如果快捷键已被占用，可在浏览器的扩展快捷键设置里修改。

扩展仅在主动触发的 HTTP 或 HTTPS 网页运行。小卡优先使用网页自带描述，缺失时尝试取文章首段的简短摘录。网页标题、链接、简短总结及阅读进度通过本机通道发送。切换标签页或导航后清除上一页的上下文，再次触发即可收录新页。

本地安装的扩展 ID 为 `cfdpgoniadilbfcmlmcalkjeckjckakg`。安装脚本根据扩展清单的公钥计算此 ID，只将该扩展列为本机通道的允许来源。工具栏出现感叹号时，可悬停查看原因。
