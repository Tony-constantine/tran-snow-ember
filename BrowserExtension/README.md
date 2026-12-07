# 雪烬浏览器伴侣

在 Edge 或 Chrome 中点雪烬图标，或按 `Alt+Shift+J`，Windows 软件会打开当前网页的收录小卡。核对标题与总结，点「保存学习足迹」写入本地记录库。悬浮球可以显示当前页面的阅读位置。

## 安装

1. 在项目目录用 PowerShell 运行 `powershell -NoProfile -ExecutionPolicy Bypass -File .\BrowserExtension\setup.ps1`。脚本会把 `Windows\TranSnowEmber.exe` 注册为当前 Windows 用户的本机连接程序。若已移动程序，给脚本加上 `-AppPath 'D:\应用\雪烬\TranSnowEmber.exe'` 并重新运行。
2. 打开 Edge 的 `edge://extensions` 或 Chrome 的 `chrome://extensions`，启用开发人员模式，选择「加载解压缩的扩展」，打开本目录。将图标固定到工具栏。
3. 打开普通 HTTPS 文章，点击雪烬图标。小卡应显示该页标题。保存后回到文章上下滚动，观察悬浮球里的百分比。如果快捷键已被占用，可在浏览器的扩展快捷键设置里修改。

扩展仅在主动触发的 HTTP 或 HTTPS 网页运行。小卡优先使用网页自带描述，缺失时尝试取文章首段的简短摘录。网页标题、链接、简短总结及阅读进度通过本机通道发送。切换标签页或导航后清除上一页的上下文，再次触发即可收录新页。

本地安装的扩展 ID 为 `cfdpgoniadilbfcmlmcalkjeckjckakg`。安装脚本根据扩展清单的公钥计算此 ID，只将该扩展列为本机通道的允许来源。工具栏出现感叹号时，可悬停查看原因。
