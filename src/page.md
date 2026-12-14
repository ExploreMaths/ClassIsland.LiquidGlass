ClassIsland.LiquidGlass 液态玻璃

给 ClassIsland 主界面加上液态玻璃材质。桌面背景原样透过玻璃层，只在边缘发生折射与色散；主界面长度变化时，玻璃以弹簧形变跟随。

渲染方式为 DirectComposition：玻璃绘制在独立的分层窗口里，由桌面复制抓取画面、GPU 着色后交给合成器提交。主界面线程只负责测量矩形与转发参数。

五种预设

Transparent 全透明：玻璃内部逐像素等于背后的桌面，不模糊、不着色，只有边缘带发生折射。

Surface 磨砂：模糊 4dp、饱和度 1.5、表面着色百分之八、内阴影百分之十二。

Adaptive 文字自适应：按玻璃背后的平均亮度在黑字与白字之间切换，带迟滞防抖。

Adaptive Full 全自适应：文字与材质一起随背景变化，亮处提亮并变模糊，暗处压暗并变清晰。

自定义：手动调整折射高度、折射量、模糊、饱和度、表面不透明度、边光与内阴影。

安装

把 cipx 放进 ClassIsland 的 data/Plugins 目录，或在应用内的插件页导入。插件本体包含 dll、manifest.yml、icon.png、README.md 与 Licenses；配置写在 Config/Plugins/classisland.liquidglass/GlassSettings.json。

设置

设置页顶部的材质预设决定材质表现，装上即生效，没有额外的全局开关。诊断日志在设置页里可直接打开。

完整说明与截图见 GitHub 仓库：https://github.com/ExploreMaths/ClassIsland.LiquidGlass
