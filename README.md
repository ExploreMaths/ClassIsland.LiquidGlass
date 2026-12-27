# ClassIsland.LiquidGlass

**完美复刻 Apple 液态玻璃（Liquid Glass）**：为 [ClassIsland](https://github.com/ClassIsland/ClassIsland) 主界面换上一块会流动的玻璃——桌面壁纸原样透过，不模糊、不着色，只在边缘实时泛起折射与色散的彩虹光；主界面长度一变，玻璃就像液体一样弹簧拉伸、过冲回弹。**有折射、有弹簧**，与 iOS、macOS 上的液态玻璃一个质感。

文字随背景自动反色（雨天等彩色图标原样保留），材质随亮度自适应，五档预设加全参数自定义，逐行开关。

渲染基于 DirectComposition：玻璃绘制在独立的分层窗口中，由 Desktop Duplication 抓取桌面纹理、GPU 着色后直接交由合成器提交，主界面线程只负责测量矩形与转发参数。

## 成品

### 主界面

![主界面](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/screenshot.png)

桌面内容不经模糊、不着色地透过玻璃，只有边缘约 12dp 的带状区域发生折射。

岛屿、圆角与行间距均保持 ClassIsland 原有布局。

### 边缘细节

![边缘折射与色散](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/detail.png)

放大后的边缘：折射带内可见桌面内容被向内弯折，色散产生轻微的彩虹纹，边光沿轮廓高亮。

### 预设对比

![Transparent 与 Surface 对比](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/presets.png)

上半为 Transparent（墙面光影原样透过），下半为 Surface（同一区域被磨平并整体提亮）。

### 文字颜色自适应

![浅色与深色背景下的文字颜色](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/adaptive-foreground.png)

同一玻璃层置于两种背景之上：浅色背景下文字转为黑色，深色背景下转为白色。

切换带有迟滞，背景亮度处于边界时不会反复闪动。

### 材质随亮度自适应

![Adaptive Full](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/adaptive-full.png)

Adaptive Full 预设下，材质本身也随背景亮度变化：深色桌面使玻璃压暗、边缘变清晰、文字转白；

浅色桌面使玻璃提亮、整体变模糊、文字转黑。

### 弹簧形变

![弹簧形变](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/wobble.gif)

行内新增组件时（布局宽度 647 → 723 DIP），玻璃先滞后，随后轻微过冲并回正。

动图由渲染器逐帧输出，按 0.5 倍速播放。

## 特性

- **真实透明**：玻璃内部逐像素等于背后的桌面，不模糊、不着色，仅在边缘带发生折射
- **SDF 折射**：圆角矩形有向距离场配合 `circleMap(1 + sd/H)` 位移曲线，弯折强度与曲率一致，取样方向指向形状内部
- **色散**：七次采样，按象限加权，四角最强、沿坐标轴为零
- **边光**：三种样式，对应上游 `HighlightStyle` 的方向光、环境光与纯色描边
- **投影**：形状偏移后整层模糊，形成柔和外阴影
- **弹簧形变**：二阶弹簧驱动玻璃宽度，组件出现或消失时平滑过渡并带过冲回弹；可在设置中开关，并有弹簧示例按钮预览
- **文字颜色自适应**：按玻璃背后的平均亮度在黑、白两档间切换，带迟滞防抖；变色方式可选「立即」或「平滑」
- **遮罩内文字独立取色**：波纹与提醒的斜切遮罩展开时，遮罩上的文字使用主题色对比色，其外的行仍按背景亮度自适应
- **逐行开关**：主界面行设置里新增「液态玻璃」开关，只有显示与不显示两态，与任何透明度设置无关；关闭的行不产生玻璃，开启的行一律显示玻璃（含背景不透明度为 0 的行）
- **五档预设**：Transparent、Surface、Adaptive、Adaptive Full、自定义

## 安装

1. 从 [Release](https://github.com/ExploreMaths/ClassIsland.LiquidGlass/releases/latest) 下载最新的 `ClassIsland.LiquidGlass-x.y.z.w.cipx`
2. 解压到便携包的 `data/Plugins/classisland.liquidglass/`，或在 ClassIsland 中通过「插件 → 从本地文件安装」导入
3. 插件加载后自动接管主界面背景，无需启用主题包

目录结构：

```
ClassIsland.exe
app-2.1.0.1-0/
data/
  Plugins/classisland.liquidglass/                        插件本体（dll、manifest.yml、icon.png、README.md、Licenses）
  Config/Plugins/classisland.liquidglass/GlassSettings.json   配置，首次运行生成
```

运行环境要求 Windows 10 及以上，具备可用的 D3D11 设备与桌面窗口管理器。

远程桌面、虚拟显示器等不支持 Desktop Duplication 的环境无法显示玻璃，设置页会给出具体原因。

## DWM 合成器模式（实验）

默认由插件自己合成玻璃再交给 DWM，玻璃会比桌面画面慢一帧。DWM 合成器模式把玻璃的绘制放进 DWM 的窗口合成阶段：注入 `dwm.exe` 的载荷在 DWM 渲染桌面的同一帧把玻璃画进渲染目标，玻璃与桌面画面同帧上屏（E2E 逐帧比对 0 错帧）。

在设置页开启：

1. 打开「由 dwm 合成器绘制（实验）」，随后出现注入入口与状态行
2. 选择 DWM 合成器路径并在检测弹窗点「启用 DWM 路径」，同意一次 UAC 授权后会自动注入（仅当下方「合成器载荷状态」离线时会出现「重试注入」按钮，点一次即可且重试期间不可重复点击）；「合成器载荷状态」显示「在线」即注入成功
3. 需要每次登录自动注入时，再打开「随登录自动注入」（注册一个登录时以最高权限运行的计划任务）

说明：

- 载荷、注入脚本与符号配置位于插件目录的 `dwm` 子目录，随插件一起分发；注入过程记录在 `%TEMP%\dwm-spike.log`
- 开启后若启动 90 秒内仍未检测到载荷心跳，自动回退到插件自绘
- `dwm.exe` 重启（含崩溃后由系统重启）会让载荷随之消失，需要重新点一次「注入」；「随登录自动注入」只在登录时触发
- 载荷按符号配置定位 dwmcore 的挂钩点；打开进程被拒绝（err=5）说明当前 dwm 受 PPL 保护
- 实验特性，目前只在 CI 的自动化环境中验证过

## 预设

设置页顶部的「材质预设」决定材质表现。插件安装后立即生效，没有额外的全局开关。

- **Transparent**：全透明。
- 模糊 0、饱和度 1.0、表面着色 0，桌面原样透过，仅在边缘折射
- **Surface**：磨砂。模糊 4dp、饱和度 1.5、表面着色 8%、内阴影 12%
- **Adaptive**：文字自适应。材质同 Transparent，仅文字颜色随背景亮度切换
- **Adaptive Full**：文字与材质全自适应。亮处提亮并变模糊，暗处压暗并变清晰
- **自定义**：使用下方自定义参数

前四档预设下，自定义参数不参与计算，数值保留；切换回「自定义」后立即生效。

## 参数

配置文件位于 `data/Config/Plugins/classisland.liquidglass/GlassSettings.json`。

### 通用

- `Preset`（默认 `adaptive`）：材质预设，
- 可选 `transparent`、`surface`、`adaptive`、`adaptivefull`、`custom`
- `ForceTransparentBackground`（默认 `true`）：将主界面行背景置为透明
- `WobbleEnabled`（默认 `true`）：是否启用弹簧形变；关闭后玻璃宽度即时贴合布局，不再形变回弹
- `WobbleStrength`（默认 1）：弹簧形变幅度
- `WobbleFrequency`（默认 2.5）：弹簧刚度，单位 Hz
- `WobbleDamping`（默认 0.6）：阻尼比，0.4 至 0.6 时保留一次可见余摆
- `AdaptiveTextTransition`（默认 `instant`）：文本变色方式，`instant` 当拍切换、`smooth` 随 0.3 秒平滑亮度过渡；Adaptive 及以上预设生效
- `AdaptiveBackgroundTransition`（默认 `smooth`）：背景（材质）变色方式，取值同上；仅 Adaptive Full 生效

### 材质

仅当 `Preset` 为 `custom` 时参与计算。

- `RefractionHeight`（默认 12）：折射带宽度，单位 dp，应小于行的圆角半径
- `RefractionAmount`（默认 24）：边缘折射位移，单位 dp
- `BlurRadius`（默认 0）：背景模糊半径，为 0 时完全透明
- `Saturation`（默认 1.0）：背景饱和度增益
- `SurfaceOpacity`（默认 0）：玻璃表面叠加的白色不透明度
- `HighlightOpacity`（默认 1.0）：边光强度，
- 语义等同上游 `Highlight.alpha`
- `HighlightStyle`（默认 `default`）：边光样式，
- 可选 `default`、`ambient`、`plain`
- `InnerShadowOpacity`（默认 0）：玻璃内侧内阴影强度
- `ShadowRadius`（默认 24）：外投影模糊半径，为 0 时不绘制
- `DepthEffect`（默认 `false`）：折射是否叠加向心分量
- `ChromaticAberration`（默认 `false`）：是否启用色散
- `AdaptiveForeground`（默认 `true`）：文字颜色是否随背景亮度切换

## 材质与自适应

### 亮度采样

在玻璃区域内降采样，按 `0.2126R + 0.7152G + 0.0722B` 求平均亮度。

亮度先以 0.3 秒时间常数平滑，随后只取两档：

- 暗背景配纯白文字，亮背景配纯黑文字，不经过中间灰阶
- 阈值带迟滞：当前为白字时，亮度需达到 0.60 才转黑；当前为黑字时，亮度需降至 0.42 才转白

文字颜色与宿主前景色设置在同一帧内更新，不会出现画面已变化而文字仍停留在旧颜色的情况。

以下情形不参与自适应：

- 组件或行自身指定的前景色，例如倒计时的强调色
- 彩色胶囊、标签等自绘表面上的文字
- 主题色遮罩内的文字，其颜色由宿主的对比色决定

插件卸载时会将 `CustomForegroundColor` 与 `IsCustomForegroundColorEnabled` 还原为原值。

### 全自适应的材质映射

Adaptive 仅调整文字颜色，材质保持 Transparent。

Adaptive Full 将材质一并交由亮度决定，与上游 Adaptive luminance glass 一致：先将亮度映射为 `l = sign(x)·x²`（`x = 2·luminance − 1`），再按符号侧取值。

亮侧（l > 0）：

- brightness 由 0.1 增至 0.5
- contrast 由 1 降至 0
- blur 由 8dp 增至 16dp
- saturation 固定 1.5

暗侧（l < 0）：

- brightness 由 0.1 降至 −0.2
- contrast 保持 1
- blur 由 8dp 降至 2dp
- saturation 固定 1.5

三项参数合成为单个颜色矩阵，平移量按 Skia 的 0 至 1 归一化分量取值，即 `t = 0.5 − 0.5·contrast + brightness`。

取值量化到 0.01 后才重新提交，静止时不产生额外开销。

E2E 会跑一次模糊自检：离屏渲染一张方波图，量出边缘 10%→90% 的宽度与剖面的二阶差分。

边缘宽度应等于 2.563 倍 sigma，二阶差分应接近零；稀疏采样会在边缘两侧留下振荡，自检因此失败。

背景模糊为半分辨率上的稠密高斯，抽头间隔固定约 1.3 texel，抽头数随 sigma 增长。

旧实现是整分辨率上的 9 抽头，间隔等于 sigma 的四分之一：

sigma 到 40px 时每 16px 才取一次样，高反差边缘会出现梳状条纹，观感接近散光。

与上游的差异：送入映射的亮度封顶为 0.85；模糊不随亮度变化，固定取 Surface 预设的半径。

主界面是一条约 110 像素高的窄带，背后压一个纯白窗口就足以让平均亮度到 1；

此时公式给出 brightness 0.5、contrast 0，平移量为 1，整条玻璃塌成纯白。

上游以整块玻璃取平均，实际很难到达 1，因此这里只对材质映射封顶，文字黑白的判断仍使用原始亮度。

## 性能

玻璃的每帧开销集中在三处：桌面抓取、GPU 着色、合成提交。

- **桌面抓取**：Desktop Duplication 直接取得 GPU 纹理，不经过 CPU 回读
- **GPU 着色**：折射、模糊、边光与内阴影在合成器侧完成，主界面线程不参与绘制
- **合成提交**：玻璃窗口与主界面窗口由 DWM 统一合成，无需额外的位图传递

几何或参数发生变化时，当帧即提交新参数并重绘上屏，不再等待固定节拍。

桌面静止时不产生抓取与重绘。

端到端延迟约为 1 至 2 个刷新周期（60Hz 下 17 至 33 毫秒）：桌面抓取本身滞后一帧，参数提交后再等待一次合成。

内存方面，连续 120 秒倒计时场景实测进程工作集维持在 284 至 478 MB，交换链尺寸恒定，句柄数量无增长。

工作集超过 1.1 GiB 时会主动回收图形缓存，避免触发宿主的内存监控。

## 诊断日志

位置：`%LOCALAPPDATA%\ClassIsland\liquidglass-diag-YYYYMMDD.log`，每天一个文件，单日不按体积切分；

启动时清理 14 天前的日志。

格式为时间戳加中文说明，例如：

```
[07:57:50.303] [DComp] 已启用：DD 抓屏 + GPU 着色 + 合成器提交
[07:58:12.104] [DRAW] 2s内 脏=4 重画=4 上屏=4 抓帧=120 带=1 屏=有
[07:59:03.771] [MEM] 进程=446MB 私有=287MB 托管=57MB 句柄=1008 交换链=2240×448 玻璃=2228×444 resize=1 SRV新建=1
[08:00:19.220] [TEXT] 布局变化后补色 12 个文本
```

反馈问题时附上该文件即可。

也可以在设置页点「上传日志」：选择日期范围（默认今天，最多 3 天，可勾选同步上传 ClassIsland 宿主日志），
上传到云端后得到一个短链接，复制链接发给我即可，不用手动拷文件。

## 构建

需要 ClassIsland 源码（含 `ClassIsland.PluginSdk`）。

两个仓库放在同一级目录，插件通过相对路径定位 SDK：

```
某个目录/
  ClassIsland/                     github.com/ClassIsland/ClassIsland
    ClassIsland.PluginSdk/
      ClassIsland.PluginSdk.csproj
  ClassIsland.LiquidGlass/         本仓库
    src/
```

```bash
git clone https://github.com/ClassIsland/ClassIsland.git
git clone https://github.com/ExploreMaths/ClassIsland.LiquidGlass.git
cd ClassIsland.LiquidGlass/src
dotnet build -c Release
```

SDK 位于其他位置时，使用 `-p:ClassIslandSdkPath=<路径>` 指向 `ClassIsland.PluginSdk.csproj`。

产物为 `bin/Release/net8.0/ClassIsland.LiquidGlass.dll`，与同目录的 `manifest.yml`、`icon.png`、`Licenses/` 一并放入 `data/Plugins/classisland.liquidglass/`。

打包时需要同时包含 `Vortice.*.dll` 与 `SharpGen.Runtime*.dll`，否则运行到 DirectComposition 初始化时会因缺少程序集失败。

## 已知限制

- 仅支持统一圆角的圆角矩形，四角半径不同的形状不适用
- 主界面无可见行时不绘制玻璃
- 内阴影强度固定为 0.15，偏移取外投影半径
- 上游整层交互中的按压缩放、拖拽位移与各向异性缩放尚未实现，弹簧目前只作用于尺寸
- 桌面复制不可用时（远程会话、虚拟显示器、设备创建失败）不显示玻璃，具体原因记录在设置页与诊断日志中
- DWM 合成器模式需要管理员注入载荷；`dwm.exe` 重启后需重新注入，且只在与符号配置匹配的 dwmcore 版本上可用

## 致谢

- [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass)：折射、色散、边光与投影的原始实现（Apache-2.0）
- [ClassIsland](https://github.com/ClassIsland/ClassIsland)：插件框架与主界面宿主

## 许可

Apache License 2.0：本项目本身见 [LICENSE](LICENSE)，上游 kyant0/AndroidLiquidGlass 的部分见 [LICENSE.AndroidLiquidGlass](LICENSE.AndroidLiquidGlass)。
