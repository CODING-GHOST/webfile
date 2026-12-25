# WebFile

基于 .NET 10 和 Avalonia 11.3.22 的局域网只读文件共享工具。选择本机目录，其他设备即可用浏览器查看和下载文件，无需安装客户端。

## 下载

从 [GitHub Releases](https://github.com/CODING-GHOST/webfile/releases/latest) 下载对应 ZIP，完整解压后运行。已包含 .NET 运行时。

| 平台 | 压缩包 | 启动 |
| --- | --- | --- |
| Windows x64 | WebFile-win-x64.zip | WebFile.exe |
| Mac Apple Silicon | WebFile-osx-arm64.zip | WebFile.app |
| Mac Intel | WebFile-osx-x64.zip | WebFile.app |

发布包未使用开发者证书签名，macOS 使用临时签名，未经 Apple 公证。系统可能阻止首次启动。可使用同版本的 SHA256SUMS.txt 核对文件。

## 使用

1. 首次启动默认监听所有 IPv4 网卡的 6688 端口，尚未共享任何目录。默认允许匿名访问。建议先在「设置」里配置用户名和密码。
2. 点击「添加目录」选择本地文件夹。同名目录自动编号。双击条目可重命名，右键可打开本地目录。多选后点击「移除」仅取消共享。
3. 点击本机地址打开网页，右键复制地址。其他设备在同一网络用浏览器打开该地址。按需允许防火墙入站访问。
4. 关闭服务会中断下载。关闭或最小化窗口会保留后台服务，通过托盘或菜单栏恢复窗口或退出。底栏显示进程内存和共享文件读取速度。

支持中文文件名、子目录浏览、HEAD 和单区间断点续传。文件以附件下载，不提供上传和远程删除。请使用真实目录路径，符号链接和目录联接不提供访问。

**仅在可信局域网使用。** HTTP Basic 认证不加密网络流量。用户名或密码任一非空即要求验证。设置页密码留空会保留原密码，需勾选清除密码并清空用户名才能恢复匿名访问。

## 配置

配置保存在当前用户的 .NET LocalApplicationData 目录下的 WebFile/settings.xml。Windows 沿用 %LOCALAPPDATA% 下的旧配置和 DPAPI 加密密码。Mac 保存加盐的 PBKDF2-SHA256 校验值。请勿跨系统复制凭据。读取配置或验证密码数据失败时不会自动启用匿名共享。

## 开发与发布

安装 .NET 10 SDK，运行以下命令。

```sh
dotnet run
dotnet run --project tests -c Release
dotnet run -c Release -- --smoke-test
```

桌面启动检查自动退出，不加载个人配置或启动 HTTP 服务。

Release 发布默认使用 Native AOT 和链接裁剪，程序与所需的 .NET 代码一起编译为原生可执行文件。请保留同目录的图形库。升级时请解压到空目录，以免旧版运行时文件残留。配置独立保存在用户目录中。

在对应平台使用 PowerShell 7 打包，输出到 dist 目录。Windows 需要 Visual Studio Build Tools 的“使用 C++ 的桌面开发”工作负载和 Windows SDK，可选用 -ToolDirectory 指定额外复制目录。macOS 需要 Xcode 命令行工具。

```powershell
./package.ps1 -Runtime win-x64
./package.ps1 -Runtime osx-arm64
./package.ps1 -Runtime osx-x64
```

主分支和 PR 通过 [GitHub Actions](https://github.com/CODING-GHOST/webfile/actions) 测试和打包。发布时更新 WebFile.csproj 中的 Version，提交后推送对应的 vX.Y.Z 标签。全部构建成功后自动创建 Release 并上传三个 ZIP 及 SHA-256 校验文件。

## 图标

[Folder Network](https://www.iconarchive.com/show/outline-icons-by-iconsmind/Folder-Network-icon.html) 由 [IconsMind](https://iconsmind.com) 提供，详见 [图标说明](assets/NOTICE.md)。
