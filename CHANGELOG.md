# 更新日志

## 2.0.0（预发布 3）

没有材质变化，这一版是给「倒计时期间内存超 1.4GiB」做可核查的版本：把 DComp 路径的内存曲线写进日志。

### 新增

- **`[MEM]` 内存日志**：DComp 帧循环每 1800 帧（60fps 约 30 秒）记一条
  `进程=…MB 托管=…MB 交换链=W×H 玻璃=W×H resize=N 帧=N`，用来确认交换链重建次数与进程占用是否收敛。
  日志位置与其它诊断行相同（ClassIsland 目录下的 `liquidglass-diag.log`）。
- E2E 新增 `wobble` 压测：每 2.4s 拉一次行宽，专门压交换链重分配与内存；`LG_MEM_LOG_EVERY` 可把日志间隔调密。

### 修复

- 补上 `_resizeCount` / `_frameCount` 字段声明（预发布 2 之后的构建错误，CS0103）。

### 已验证

- 38 秒晃动压测：交换链只重建 5 次（此前每帧 1 次），最后一次重建之后 9 秒进程占用只 +2MB，
  不再是每帧重建 6 张纹理那种斜坡。

## 2.0.0（预发布 2）

在预发布 1 的基础上把材质口径和文字取色都收回到上游，观感与 1.3.x / README 截图一致。

### 观感

- **默认档回到 README 的观感**：Adaptive = 桌面原样透过 + 文字颜色自适应（模糊 0、饱和 1.0、surface 0）。
  预发布 1 里把上游 `AdaptiveLuminanceGlassContent` 当成默认档，亮壁纸下整个岛被压成近白（实测岛内
  249,242,228 / 桌面 193,177,156），和 README 完全不是一个东西。上游那一档现在只放在 **Adaptive Full**。
- **边缘彩色默认关闭**：上游只有 Magnifier 演示把 `chromaticAberration` 设为 true，playground 及其余都是 0，
  README 截图里也没有彩边。需要彩边去设置里打开「边缘彩色」。
- **边光强度按上游 alpha 缩放**：Default 0.5、Ambient 0.38、Plain 0.38（此前按强度 1.0 直接铺，
  顶边是一整条纯白粗边）。DComp 与 legacy 两条路径都改了。

### 修复

- **文字变色慢半拍**：取色改用当帧原始亮度判定（0.3s 平滑只留给材质）；材质不随亮度变的档不再等玻璃 ack；
  先刷新可见文本再写宿主 `CustomForegroundColor`。实测亮度阶跃 → 文字翻档 **0~2ms**。
- **Adaptive Full 的模糊曲线**回到上游：亮度映射 `l = sign(x)x²`，blur `8→16dp / 8→2dp`，
  brightness `0.1→0.5 / 0.1→−0.2`，contrast `1→0 / 1`，饱和 1.5。

### 工程

- 新增 `CONTRIBUTING.md`：写明上游基准提交、合成顺序、两档预设的逐项数值、8 条视觉判据与 E2E 验收方法。
- E2E 新增 `wallmode=photo`：用 README 那张窗影照片铺屏，直接和 `docs/*.png` 对照。

## 2.0.0（预发布 1）

边缘观感与 1.3.x 不同——这是把折射方向对齐上游 `Lens.kt` 的结果，不是回归。

### 观感变化

- **折射位移改为定向内侧**：上游 `effects/Lens.kt` 传的是 `setFloatUniform("refractionAmount", -refractionAmount)`，
  即 `refractedCoord = coord + d*grad` 取样点落在形状内部，边角呈放大镜式压缩。我们此前一直按正号代入（向外取样），
  并用「采样放开到整屏」掩盖由此产生的黑边；现在符号、采样范围、色散 coverage 三处一起回到上游语义。
- 折射越界不再发生：采样点永远在岛内，边缘不会再缺色。

### 新增

- **DComp 渲染路径**（`LG_RENDER=dcomp`，默认仍是旧 Skia 烘焙）：桌面抓屏 → GPU 着色 → DirectComposition 交换链提交，
  不再回 CPU 烘焙。
- **逐行透明度**：每行按自身 α 生成玻璃，α<0.02 不生成岛；合并（`IsIslandSeperated=false`）只在可见行之间进行并保留最大 α，
  投影随 α 同步淡出。悬浮淡出时玻璃与文字一起变淡。
- **文字反色与玻璃帧同帧**：`Update` 返回参数版本，交换链 Present 后回写 `PresentedVersion` 并回调 UI 线程，
  文字翻档要等带新参数的玻璃帧真正上屏才生效（50ms 兜底），不会再出现「文字先翻、玻璃后跟一帧」。

### 修复

- DComp 路径的亮度从未被测到（`Luminance` 事件没人订阅、旧路径的 `_frame` 在该路径为空），
  自适应前景/背景恒为 0.5、文字实际上从不反色；改为订阅交换链 8×8 降采样回读（250ms 一次）。

### 工程

- E2E 增加等宽字符壁纸（`wallmode=glyph`）与 45° 斜线壁纸（`wallmode=diag`）、行透明度强制（`opacity`）、
  黑白 2s 交替背景（`flickmode=bw`）与合成亮度阶跃（`fakelum=on`），用于确定性验证折射与文字同帧。
