<p align="center">
  <img src="site/assets/clipbar-mark.svg" width="88" height="88" alt="ClipBar">
</p>

<h1 align="center">ClipBar</h1>

<p align="center">
  ClipBar 帮助 Windows 用户在本机找回、整理并粘贴复制过的文本、图片和文件。
</p>

<p align="center">
  <a href="https://clipbar.us.ci"><b>官网</b></a>
  &nbsp;·&nbsp; <a href="https://github.com/xiaopeng66/ClipBar/releases/latest">下载</a>
  &nbsp;·&nbsp; <a href="#安装">安装</a>
  &nbsp;·&nbsp; <a href="#常见用法">用法</a>
  &nbsp;·&nbsp; <a href="#界面预览">界面预览</a>
  &nbsp;·&nbsp; <a href="#从源码构建">构建</a>
  &nbsp;·&nbsp; <a href="#已知限制">已知限制</a>
</p>

<p align="center">
  <img src="site/assets/screens/history-light-420.webp" width="320" alt="ClipBar 主面板示例（浅色）">
  &nbsp;&nbsp;
  <img src="site/assets/screens/history-dark-420.webp" width="320" alt="ClipBar 主面板示例（深色）">
</p>

## 安装

在 Windows x64 上从 [Releases](https://github.com/xiaopeng66/ClipBar/releases/latest) 选择一种程序下载。

| 文件 | 说明 |
| --- | --- |
| `ClipBar-Setup-*.exe` | **推荐**。按用户安装，创建开始菜单快捷方式和卸载入口，无需管理员权限。卸载时保留历史与设置。 |
| `ClipBar-win-x64.exe` | 自包含便携版，双击即可使用，无需预装 .NET。 |
| `ClipBar-lite-win-x64.exe` | 轻量版，需安装与项目目标框架匹配的 [.NET 桌面运行时](https://dotnet.microsoft.com/download/dotnet)（x64）。 |
| `SHA256SUMS.txt` | 以上三个文件的 SHA-256 校验值。 |

### 从源码构建

在 Windows 上准备 PowerShell 和与 [应用项目](src/ClipBar.App/ClipBar.App.csproj) 目标框架匹配的 .NET SDK。进入仓库后执行以下命令，输出目录必须尚不存在，且与源码目录分离。

```powershell
$workspace = Split-Path $PWD -Parent
.\build.cmd (Join-Path $workspace 'clipbar-build') $workspace
```

自包含版和轻量版分别输出到 `clipbar-build\standard\ClipBar.exe` 和 `clipbar-build\lite\ClipBar.exe`。分发文件和校验清单位于 `clipbar-build\release-assets\`。需要离线构建时，可直接调用 `scripts/package.ps1`，用 `PackageSource` 指定本地 NuGet 源。路径须为绝对路径，不含 `..`。

如需安装包，安装 [Inno Setup](https://jrsoftware.org/isdl.php)，在同一窗口用刚生成的自包含版执行以下命令。脚本会把安装包的校验值追加到 `release-assets\SHA256SUMS.txt`。

```powershell
$src = Join-Path $workspace 'clipbar-build\release-assets\ClipBar-win-x64.exe'
$dst = Join-Path $workspace 'clipbar-build\installer'
.\scripts\build-installer.ps1 -SourceExe $src -OutputDirectory $dst
```

## 常见用法

1. 启动 ClipBar，复制一段文字、图片或文件。
2. 在需要粘贴的位置按 `Win+Alt+V` 唤出主面板，输入关键词或按类型、来源和收藏夹筛选。
3. 单击条目或按 `Enter`。主面板会先复制内容，再尝试贴回原来的输入框。可在设置中关闭自动粘贴，只复制内容。

| 快捷键 | 作用 |
| --- | --- |
| `↑` `↓` | 在列表中移动选择 |
| `Enter` | 使用选中条目 |
| `Delete` | 删除选中条目 |
| `Ctrl+P` | 固定或取消固定记录 |
| `Ctrl+F` | 聚焦搜索框 |
| `Esc` | 关闭面板或浮动列表 |

### 查找和整理

- 历史按时间分组，支持搜索文本、文件名和来源应用。结果较多时，可前往首页、上一页、下一页或末页。
- 在主面板或紧凑列表中悬停可查看已保存的长文本、文件路径或图片。捕获时如有截断，预览会提示。
- 固定常用条目，或通过星标把条目放入收藏夹。删除收藏夹会保留其中的历史记录。误删单条记录后可在底部提示消失前撤销。
- 右键菜单提供粘贴为纯文本、图片另存为和 Bing 搜索等操作。

### 面板和偏好

- 单击标题栏图钉可临时保持主面板打开。启用「默认保持主面板打开」后，粘贴或切换应用时面板仍然可见。旧的「粘贴后保持」偏好会迁移到此设置。
- 启用浮动剪贴板后，在支持的输入框内按住鼠标左键不动即可唤出浮动按钮。松开后将指针移到按钮上可展开紧凑列表。也可开启拖选文字后显示浮动按钮。
- 设置中可调整快捷键、浅色或深色主题、图片预览大小、面板位置和开机启动。显示语言支持简体中文和英文，保存后重启生效。
- 托盘菜单可暂停或恢复捕获、打开设置和检查更新。启动时检查更新可以关闭，程序只读取版本信息，安装由用户决定。

### 历史和备份

普通历史保留上限只计算未固定且未收藏的记录。**设为 `0` 会清理现有普通历史，以后新增的普通记录也会立即清理。** 如需全部保留，请勾选「无上限保存历史」。降低上限需要删除记录时，先核对提示中的清理数量。

默认数据目录为 `%LOCALAPPDATA%\ClipBar\`。使用 `--data-dir` 或便携模式时，以「打开数据目录」显示的位置为准。

```text
history.db     剪贴板历史（SQLite）
images\        图片文件
settings.json  设置
app.log        运行日志
backups\       旧数据库升级前的快照（如有）
```

「清空当前历史」会删除活动历史中的固定项和收藏项，保留空收藏夹。`backups\` 内的升级快照可能含有敏感历史，不会随清空操作删除，也没有自动清理期限。快照不包含图片文件和设置，完整备份时请另行保存这些文件。

### 界面预览

| 浅色示例 | 深色示例 |
| --- | --- |
| ![搜索高亮](site/assets/screens/search-light-detail.webp) | ![搜索高亮](site/assets/screens/search-dark-detail.webp) |
| ![固定记录](site/assets/screens/pinned-light-detail.webp) | ![固定记录](site/assets/screens/pinned-dark-detail.webp) |
| ![紧凑列表](site/assets/screens/compact-light.webp) | ![紧凑列表](site/assets/screens/compact-dark.webp) |

## 已知限制

- 仅提供 Windows x64 构建。普通权限实例不会自动粘贴到管理员权限窗口。无法确认目标输入框时，请检查提示并手动粘贴。
- 历史保存在本机，不做云同步。使用 Bing 搜索时，检索词会发送给 Bing，可在设置中关闭此菜单项。
- 历史可能包含敏感内容，清空操作无法保证安全擦除。可暂停捕获、按进程名排除应用，或关闭图片、文件和 HTML 捕获。

## 安全

发现安全问题，请通过[维护者主页](https://github.com/xiaopeng66)列出的邮箱私下报告，避免公开披露可利用的细节。

## 贡献

欢迎提交改进建议和 Pull Request。请先移除真实剪贴板内容、账号信息和其他个人数据。

## 许可

MIT，见 [LICENSE](LICENSE)。
