# i-Zijin 校园网助手

宿舍的 Wi-Fi 每晚都会断，第二天早上要手动连 SSID、等门户跳转、再把账号密码填一遍。烦得不行，就写了这个。

一个很小的 Windows 桌面程序。开机自启，发现没网就自己去连、自己去认证，然后缩在托盘里不动。C# + WPF，整个程序就一个 `.cs` 文件，没引任何第三方包。

## 大概怎么跑的

每一轮循环做这几件事：

1. 先看时间。工作日 23:00 到早上 06:00 是断网时段，这段时间什么都不做，省得反复重连刷日志
2. 用 `netsh wlan connect` 连 SSID，默认 `i-Zijin`，界面里能改
3. 联网检测打四个地址：微软的 `connecttest.txt`、苹果的 captive portal、小米和华为的 `generate_204`。四个都通才算通，只打一个容易被门户劫持骗过去，看着像连着网其实没认证
4. 不通就抓门户地址，请求探测地址，从 302 的 `Location` 里把重定向的门户 URL 捞出来
5. 拿到 `index.jsp?...` 那串会话参数，路径换成 `InterFace.do`、query 换成 `method=login`，POST 上去
6. 等一会儿，下一轮

门户是 Dr.COM 那一套，`InterFace.do?method=login`，POST 里带 `userId`、`password`、`service`、`queryString`。

## 支持的服务

界面里是个下拉框：

- 校园网
- 中国移动
- 中国联通
- 中国电信

后三个的 service code 是双重 URL 编码的（`%25E7%25A7%25BB%25E5%258A%25A8` 这种），跟门户本身的行为有关，照抄能过。

## 界面状态

一共七种，截图在 `docs/` 里：

| 状态 | 什么情况 |
| --- | --- |
| 等待连接 | 刚开始，还没探测 |
| 等待认证入口 | 没认证，正在找门户 |
| 非认证时段 | 落在 23:00–06:00，不动 |
| 正在连接 | 在连 Wi-Fi |
| 正在认证 | 在提交账号 |
| 连接正常 | 四个探测地址都通 |
| 需要检查 | 出错了，看日志 |

点标题栏的“−”只是最小化，后台认证继续跑。点“×”或 Alt+F4 才是真退出，会连当前那轮后台任务一起停掉。

关窗口不影响开机自启的设置，下次登录 Windows 还是会起来。想彻底关掉得点“停止自动认证”，那个会把自启项一起清掉。

## 账号密码存在哪

没有硬编码在代码里。运行时账号存到 `%LOCALAPPDATA%\i-Zijin Assistant\settings.bin`，用 DPAPI 加密（`CurrentUser` 作用域，附加熵 `i-Zijin-AutoLogin-v1`）。机器绑定的，拷到别的电脑上解不开。

同目录下还有两个文件：

- `status.txt`：当前状态，托盘图标读它
- `activity.log`：认证记录

这三个都是运行时生成的，别提交进仓库。

## 开机自启

写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名 `i-Zijin Assistant`，内容是 `"<exe路径>" --background`。

注册表写不进去（权限或者被安全软件拦了）就退回另一个方案：在启动文件夹里建快捷方式，`WindowStyle` 设成 7，启动时窗口不闪。

界面上那个勾选框的状态另外存一份在 `HKCU\Software\i-Zijin Assistant` 的 `AutoStartEnabled` 里。这样即使自启项被清掉了，程序也知道你上次是不是想开着它。

## 编译

没有 `.sln` / `.csproj`，就一个文件，直接拿 `csc` 编。要 .NET Framework 4.8 的引用程序集：

```powershell
$ref = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /target:winexe `
  /out:"i-Zijin-Assistant.exe" `
  /win32icon:izijin-icon.ico `
  /r:"$ref\PresentationFramework.dll" `
  /r:"$ref\PresentationCore.dll" `
  /r:"$ref\WindowsBase.dll" `
  /r:"$ref\System.Xaml.dll" `
  iZijinAssistant.cs
```

出来的 exe 大概 42 KB。

`System.Drawing` 别加进去，`csc` 默认已经引了，重复引用会报 CS1703。

`build.ps1` 里就是这个命令，省得每次敲一长串。

## 命令行参数

- 不带参数：正常开界面
- `--background`：不弹窗，只跑后台认证，开机自启走的是这条
- `--render <状态名> <输出路径>`：把某个状态的窗口渲染成 PNG，双倍分辨率。`docs/` 里那些截图就是这么出来的

## 已知的问题

- 只在 `i-Zijin` 这个门户上验证过。Dr.COM 版本很多，参数名或者跳转方式不一样就跑不通
- `netsh wlan connect` 要网卡和驱动支持，虚拟网卡、部分 USB 网卡会失败
- 断网时段写死在工作日 23:00–06:00，周末和节假日不区分。学校规则变了得改代码
- 一个程序只认一个 SSID，没做多套配置
- 托盘图标是手画的，不太好看

## 免责

自己用的东西，账号密码存在自己机器上。别拿去干别的。