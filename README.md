# 华容镜 RaceLens

用手机当相机，给华容道竞速计时的桌面工具。手机浏览器推流，电脑端识别盘面、自动停表、记录成绩，窗口直接丢给 OBS 直播。

不是网页版拼图游戏。它只做一件事：盯着你的手，把时间掐准。

## 工作方式

两条链路各走各的：直播画面走视频轨（手机硬件编码），识别走 DataChannel（低分辨率 JPEG）。

```
手机浏览器                          电脑 (WinUI 3)
  getUserMedia (1920×1080@30)       ┌──────────────────────────────────┐
    │                               │ TcpListener + SslStream          │
    ├── 视频轨 (H.264 硬件编码) ───▶│ 中转信令 /video-offer /video-answer│
    │   4Mbps, 30fps                │      ↓                            │
    │                               │ 内嵌 WebView2 播放页 → 直播画面    │
    │                               │                                  │
    └── canvas 1280×720            │ POST /offer → SDP                │
        toBlob(JPEG q=0.70, 10fps) │ RTCPeerConnection                │
        DataChannel 分片 ────────▶│   └─ FrameAssembler              │
        (12 字节头)                │        ↓ JPEG 重组                │
                                   │ WIC BitmapDecoder → BGRA         │
                                   │ FrameBus (单槽 latest-wins)       │
                                   │     ├──────────┐                  │
                                   │  UI 30fps   Vision 100ms          │
                                   │  WriteableBitmap  OpenCvSharp     │
                                   └──────────────────────────────────┘
```

视频轨给直播用：浏览器把摄像头轨道直接交给系统的视频编码硬件，1080p30 只要 4Mbps，画质和流畅度都不是 canvas.toBlob 那条路能比的。识别只需要 400×500，720p 的 JPEG 绰绰有余，帧率掉一点也不影响判定。

识别跑在独立线程，UI 线程只负责把 BGRA 拷进 `WriteableBitmap.PixelBuffer`，没有 BitmapImage，也没有 PNG 编解码往返。

## 题库与计时流程

仓库根目录的 `levels.csv` 是 600 关官方题库，每行 `关卡,摆法`，摆法是 20 个字符、4 列 × 5 行行优先：

| 字符 | 含义 |
| --- | --- |
| `0` | 空格 |
| `1` | 曹操（占 2×2 四格） |
| `2`..`6` | 长条（1×2 或 2×1），同一块用同一字符 |
| `7` | 兵（1×1） |

右侧面板会把这个摆法画成 4 列 × 5 行的小棋盘。**用题库** 开关决定计时怎么起步：

- **用题库**：点「开始计时」先出题，盘面按图摆好后视觉识别到摆法一致，自动开始走表（也可以再点一次按钮强制开始）。摆的过程中不计时。
- **自由摆**：点「开始计时」直接走表，开表前会做一次合规检查（2 空格、1 个曹操、3~5 个长条、2~6 个兵），不合规响一声并在底部写明原因。

走表过程中：

- **暂停 / 继续**：暂停的时间不计入成绩，继续后接着累计。
- **结束本关**：立刻停表并写一条记录；终局判定到曹操压住出口 2×2 时也会自动停表。
- **重置**：回到待机，不动记录。

窗口默认 1600×900，可直接被 OBS 的「窗口采集（Windows 10 1903+）」抓到。

注意 `levels.csv` 里的摆法只描述「哪格有方块 + 曹操在哪」，长条编号只是用来区分不同的长条，不代表具体是哪个武将。

## 环境

- Windows 10 1903 及以上（OBS 的 WGC 捕获需要）
- .NET 8 Desktop Runtime（不是 ASP.NET Core 运行时，程序不依赖它）
- Windows App Runtime 1.7
- 手机和电脑连同一个 Wi-Fi

发布：

```powershell
dotnet build src/RaceLens.App/RaceLens.App.csproj -c Release
.\src\RaceLens.App\bin\Release\net8.0-windows10.0.19041.0\RaceLens.exe
```

## 使用顺序

1. 双击 `RaceLens.exe`。窗口底部会显示一到两行推流地址，形如 `https://192.168.1.20:8443/`。两行表示这台机器同时有有线网卡和无线网卡，手机在哪个网络上就开哪个地址。
2. 手机浏览器打开这个地址。**首次会提示「您的连接不是私密连接」**，点「高级」→「继续前往」。这是本机自签名证书，只为让浏览器允许调用摄像头，不是网站故障。
3. 允许摄像头权限，点「开始推流」。电脑端左上角状态变绿、出现画面。
4. 把盘面摆成开局，点「标定空盘」。程序记下每格的基准亮度——**不标定的话明暗判断没有参照，出口占用读数会不准**。
5. 点「开始计时」，手离开画面开始解。
6. 曹操块卡进出口区域并稳定 5 帧，自动停表，成绩进记录表。
7. 「导出记录」把 CSV 写到桌面，「重置」清空当前计时。

## 手机连不上怎么查

按顺序排，能定位到具体是哪一层断了：

1. **看手机页面顶上那行字**。正常会写 `https 安全上下文正常 · 摄像头接口就绪`；如果是红底报错，照着它给的结论改就行。
2. **看电脑端底部提示**。手机只要请求过一次页面，底部就会显示「手机已打开页面 /」。一直不出现，说明请求没到这台机器，是网络层的事：
   - 手机和电脑不在同一个 Wi-Fi。最常见的坑是电脑插网线、手机连的是另一台路由器。
   - 地址输错。双网卡时两个 IP 往往只有一个通，换另一个试。
   - Windows 防火墙拦了。管理员 PowerShell 里放行本程序：
     `New-NetFirewallRule -DisplayName "RaceLens" -Direction Inbound -Program "<RaceLens.exe 完整路径>" -Action Allow`
3. **页面能开、点「开始推流」失败**。页面会按浏览器报的错给中文原因：权限被拒、摄像头被别的应用占着、浏览器没有 `navigator.mediaDevices` 等。
4. **页面能开、摄像头也给了、电脑端却一直「待连接」**。说明 WebRTC 的 UDP 打不通，多半是路由器开了 AP 隔离 / 客户端隔离，关掉。
5. **别用微信、QQ 的内置浏览器**。它们经常禁掉摄像头接口，用 Chrome / Safari / Edge。
6. **iOS 比 Android 更严**。Safari 除了「继续前往」，还可能要进「设置 → 通用 → 关于本机 → 证书信任设置」手动信任一次。

## 拍照要求

- 手机要固定住，别手举。识别依赖帧间稳定，晃动会让格子状态在阈值边缘反复跳。
- 面对盘面俯拍，**让棋盘外框占满取景框**。程序会自动找最大的四边形轮廓做透视校正；棋盘在画面里占比太小时会退回整帧缩放，那时格子会对不齐。
- 光线均匀。反光和阴影是黑面识别的主要干扰源。

## 黑面方块怎么认

磁吸方块反面纯黑，在镜头下几乎没有纹理，常规轮廓法在这里会全军覆没：黑框和黑面同色，梯度为零，连四边形都不存在。所以分三层处理。

**第一层：白色实心圆点（主方案）**
在反面中心贴一枚白色圆点。逐格 ROI（校正后每格 100px，内缩 12px 取 76×76）→ 高斯模糊 → 自适应阈值 → 开运算 → 找轮廓 → 按面积占比 2%~60%、圆度 4πA/P² ≥ 0.75、填充率 ≥ 0.65 三个条件筛 → 通过则判为黑面。阈值用逐格自适应而不是全局，就是为了扛住环境光不均匀。

**第二层：反相 ArUco（可选）**
不想贴白点就在黑面上贴 ArUco，但要贴白底衬垫（四周留白至少边长 20%），或者用 `Cv2.BitwiseNot` 生成反相码并把 `DetectorParameters.DetectInvertedMarker` 打开。直接贴标准黑框 ArUco 到纯黑面上一定失败，原因同上：候选四边形来自暗区轮廓，黑框和黑面同色就找不到。

**第三层：亮度差分（兜底）**
标定空盘时记下每格基准亮度，之后逐格比较：亮度低于 `min(74, 基准-45)` 判黑面；与基准差超过 26 判有块；其余判空。这一层不需要任何标记，代价是依赖标定和稳定光照。

判定逻辑在 `src/RaceLens.Vision/BoardAnalyzer.cs`，三层是串联的，任一层命中就返回。

## 关于「块划分」

不需要知道哪块是曹操哪块是关羽，只需要知道哪格被占。块的分组不能靠像素连通域——方块之间的缝只有 1~2px，低于噪声水平，而且一个 1×2 和两个相邻的 1×1 在占用图上完全一样。真要分块得靠 id 或类别编码，本工具不做。

## 降延迟

链路固定为 1920×1080（竖屏时 1080×1920）/ 15fps / JPEG q=0.58，约 3MB/s。JPEG 只在传输链路上，进到桌面端立刻解成 BGRA，渲染侧不做任何再编码。

帧传递是单槽 latest-wins：网络抖一下堆积十帧，队列式消费会让延迟不断累积，单槽直接覆盖就没这个问题，代价是丢帧——对计时工具来说丢帧可以接受，延迟累积不行。

识别按 100ms 固定节拍取最新帧，实测 ~7 次/秒，单次 7~15ms。

## OBS 捕获

WinUI 3 走 DirectComposition 渲染，**BitBlt 抓不到窗口内容**，捕获源必须选「窗口采集 (Windows 10 1903 及以上)」，即 WGC 方式。选老式的 BitBlt 采集会得到一片黑。

## 项目结构

```
src/
  RaceLens.Core/     纯契约：record + interface，零依赖
  RaceLens.Vision/   OpenCvSharp：对齐、格子分类、终局判定
  RaceLens.WebRTC/   SIPSorcery + 裸 TcpListener/SslStream 服务
  RaceLens.App/      WinUI 3 界面、计时、记录
    wwwroot/         手机端页面（单文件，无构建步骤）
```

依赖方向单向：App → {Core, Vision, WebRTC}，Vision 和 WebRTC 都只依赖 Core，彼此不认识。

## 打包成 MSIX

不需要 Visual Studio。`packaging\build-msix.ps1` 用 NuGet 里的 SDK 工具链（`makeappx` / `signtool`）手工拼包，一条命令出三个产物：

```powershell
pwsh -File packaging\build-msix.ps1              # 版本号默认 1.0.0.0
pwsh -File packaging\build-msix.ps1 -Version 1.0.1.0
```

跑完在 `artifacts\` 下：

| 文件 | 用途 |
| --- | --- |
| `RaceLens.msix` | 单架构包，本地安装测试用 |
| `RaceLens_1.0.0.0_x64.msixbundle` | 分发包，含 .cer |
| `RaceLens_1.0.0.0_x64.msixupload` | 上传到 Microsoft Store 的那种格式 |

首次运行脚本会自动生成自签名代码签名证书 `packaging\RaceLens.pfx`（密码 `racelens`）并导出 `RaceLens.cer`。装包前本机要先信任这张证书：

```powershell
# 管理员 PowerShell
Import-Certificate -FilePath packaging\RaceLens.cer -CertStoreLocation Cert:\LocalMachine\Root
```

`pfx` 含私钥，已经在 `.gitignore` 里，别提交。

### 打包时踩过的两个坑（改脚本前先读）

**包里不能有 `resources.pri`。** 一旦应用带自己的 pri，XAML 的 `ms-appx:///` 就只在这个 pri 里找，WinUI 默认主题 `Microsoft.UI.Xaml/Themes/themeresources.xaml` 找不到，启动直接 `XamlParseException`。不带 pri 时它会回落到 WindowsAppRuntime 框架包自带的资源。所以脚本里只有 `App.xbf` / `MainWindow.xbf` 被复制进包根目录，没有 makepri 这一步——少了 xbf 会崩在 `LoadComponent`，多了 pri 会崩在 `InitializeComponent`。

**publish 必须关掉 bootstrap。** 脚本用的是 `-p:WindowsAppSdkBootstrapInitialize=false`。有 package identity 的时候 bootstrapper 会去找框架包版本并失败（`ERROR 0x80070032`），进程静默退出，连 `startup.log` 都不写。只加 `-p:WindowsPackageType=MSIX` 不管用。

### 重装要卸载

版本号没变、内容变了会被拒绝（`0x80073CFB` 提供的程序包已安装且禁止重新安装）。先 `Get-AppxPackage RaceLens.Huarong | Remove-AppxPackage` 再装，或者调 `-Version`。

## 已知限制

- 只认「出口 2×2 被占满 + 稳定 5 帧」作为终局，不校验整体还原成开局排列。想要更严格的判定，在 `BoardAnalyzer` 里加模板匹配。
- 没有空盘基准时不做终局判定——宁可不判，也不能凭猜停表。
- 自签名证书按当前局域网 IP 生成在 `%LOCALAPPDATA%\RaceLens\` 下，换网段会重新生成，手机需要重新点一次「继续访问」。
- 只支持一台手机推流，后连的会顶掉前面的连接。
- 启动日志写在 `%LOCALAPPDATA%\RaceLens\startup.log`，连不上时先看这个。成绩记录在同一个目录的 `records.csv`。