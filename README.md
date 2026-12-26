<p align="center">
  <img src="assets/icon.png" width="96" height="96" alt="Liquid Glass Windows Icon" />
</p>

# Liquid Glass Windows (`LiquidGlass.WinUI`)

基于 [liquidglass.onemorethink.dev](https://liquidglass.onemorethink.dev/docs)（MIT）与 `liquid-glass-android` 1:1 移植的独立可复用 **Windows 原生 WinUI 3 + Win2D + Direct2D HLSL 液态玻璃纯组件库**（.NET 8 / C# 12）。

- **纯组件库、零冗余外部框架依赖**：仅依赖 `Microsoft.WindowsAppSDK`（1.6）与 `Microsoft.Graphics.Win2D`（1.3.2），可直接以项目引用或 NuGet 包形式接入任意 WinUI 3 桌面应用
- **三层自动演进 HLSL 折射管线**：
  1. **构建期 `fxc.exe` 双阶段预编译字节码**（自动探测 Windows 10/11 SDK 并以 `lib_4_0` `D2D_FUNCTION` + `ps_4_0` `D2D_FULL_SHADER` `/setprivate` 编译嵌入 `Shaders/*.bin`，支持 Direct2D Shader Linking 且启动零延迟）
  2. **零配置运行时 `D3DCompile`**（通过 Windows 10/11 系统自带的 `d3dcompiler_47.dll` 即时编译嵌入的 `ps_4_0` HLSL 源码）
  3. **Win2D GPU 矢量磨砂自动降级**（多层磨砂渐变、方向性高光描边、阴影与完全一致的阻尼弹簧物理）
- **真物理液态光学**：Apple 连续超椭圆（Squircle 0.8125）与圆角 SDF、斜面法线、径向放大、边缘折射与 R/G/B 色散、12-bit 伽马加权三通道可分离磨砂模糊、边缘高光与焦散、指针跟随光斑、Metaball 液滴融合（`smin`）以及 5-Tap 色散波浪转场
- **桌面端原生体验**：完整支持高 DPI 缩放、鼠标悬停与手型光标、滚轮交互（如 `GlassDateReel`）、键盘无障碍（`Enter` / `Space` / `Escape`），以及**静止零开销**的 `CompositionTarget.Rendering` 驱动循环，自动遵守 Windows 系统“显示动画”无障碍设置（`UISettings.AnimationsEnabled`）

## 目录结构

- `LiquidGlass.Windows.sln` — 解决方案文件（`AnyCPU` / `x64` / `x86` / `ARM64`）
- `Directory.Build.props` — C# 12、`Nullable=enable`、`ImplicitUsings=disable` 统一配置
- `src/LiquidGlass.WinUI/` — 独立 WinUI 3 类库项目（`net8.0-windows10.0.19041.0`）
  - `Shaders/` — 3 套 Direct2D `ps_4_0` HLSL 着色器：`GlassLens.hlsl`、`GlassMetaball.hlsl`、`GlassWaveSweep.hlsl`
  - `Core/` — 核心渲染与物理引擎：`GlassTokens.cs`、`GlassSpring.cs`、`GlassImageMath.cs`、`GlassFrameLoop.cs`、`GlassShaders.cs`、`GlassBackdropLayout.cs`、`GlassRenderer.cs`、`GlassSurfaceView.cs`、`GlassIcons.cs`（27 个矢量图标）、`GlassMotionViews.cs`（`GlassCounter`、`GlassSwapText`）
  - `Components/` — 全部 **22** 个液态玻璃组件与浮层基础组件 `GlassPopupOverlay.cs`
- `tests/LiquidGlass.Core.Tests/` — 跨平台 xUnit 单元测试（`net10.0`，可在 macOS / Linux / Windows 上运行弹簧物理、数学工具、伽马磨砂模糊与 HLSL CBuffer/资源契约校验）
- `.github/workflows/ci.yml` — GitHub Actions CI（Ubuntu 跨平台单测 + Windows 双路径 FXC `/WX` 校验、x64/ARM64 构建与 `AnyCPU` NuGet 打包）

## 已移植的全部 22 个组件

| # | 动词 | 组件 | 说明 |
|---|---|---|---|
| 01 | Press | `GlassButton` | 指针按压弹簧膨大、高光跟随、折射真实底图、键盘与手型光标支持 |
| 02 | Merge | `GlassActionButton` | 箭头液滴融进主胶囊 → 旋转加载 → 自绘对勾与逐字切换 |
| 03 | Travel | `GlassTabs` | 分段控件透镜滑块，拖动放大并弯曲折射底下文字 |
| 04 | Navigate | `GlassTabBar` | 底部浮动导航栏，拖过两端整条橡皮筋拉伸回弹 |
| 05 | Flow | `GlassBadge` | 跑马灯文字流经玻璃胶囊并在弧面边缘折射弯曲 |
| 06 | Drag | `GlassSlideToConfirm` | 滑块随速度拉伸形变，支持快滑确认 |
| 07 | Hold | `GlassCard` | 玻璃容器卡片（支持 `Frosted` / `Clear` / `Hybrid` / `Liquid`） |
| 08 | Slide | `GlassSlider` | 拖动时滑块展开为宽透镜折射刻度轨道 |
| 09 | Flip | `GlassSwitch` | 切换途中旋钮膨大成透明水珠透镜 |
| 10 | Tick | `GlassCheckbox` | 玻璃方/圆复选框，路径动画自绘对勾 |
| 11 | Stretch | `GlassSelect` | 下拉菜单与触发按钮间拉伸液态颈部后平滑断开 |
| 12 | Share | `GlassButtonGroup` | 多按钮共享同一块连续玻璃本体与连贯光斑 |
| 13 | Open | `GlassDropdownMenu` | 液态玻璃下拉操作菜单 |
| 14 | Unfold | `GlassPopover` | 按钮原地展开为轻量玻璃浮层面板 |
| 15 | Grow | `GlassMenu` | 按钮玻璃本体平滑生长为完整上下文菜单 |
| 16 | Find | `GlassSearch` | 空闲时分步长出辅助液滴，输入时收拢并弹出清除液滴 |
| 17 | Type | `GlassInput` | 输入内容后右侧液滴分离为清除按钮 |
| 18 | Rise | `GlassDialog` | `0.30` 遮罩 + 中心弹簧过冲升起的 38 DIP 同心圆角玻璃弹窗（支持 `Escape` 与外部点击关闭） |
| 19 | Expand | `GlassAccordion` | `Pills` 紧凑胶囊宽高双轴变形展开为卡片 / `Tiles` 弹簧分片展开 |
| 20 | Arrive | `GlassToaster` | 非模态点击穿透通知堆栈、到达微倾、堆叠折叠隐藏底层文字、点击展开与横滑关闭 |
| 21 | Spin | `GlassDateReel` | 3D 圆柱滚筒日期轮（闰年天数自动校准、惯性甩动、点击旋入、桌面鼠标滚轮） |
| 22 | Turn | `GlassSweep` | HLSL 5-Tap 全屏色散波浪畸变转场（含径向波与平滑渐变降级） |

另附辅助与底层组件：`GlassBackdropLayout`（实时双缓冲底图采集）、`GlassSurfaceView`（通用玻璃表面容器）、`GlassCounter`（等宽数字滚动鼓）、`GlassSwapText`（逐字切换动效）、`GlassIcons`（27 个 Win2D 矢量图标）。

## 接入你的 WinUI 3 项目

### 1. 添加项目引用

在宿主 WinUI 3 App 的 `.csproj` 中引入类库：

```xml
<ItemGroup>
  <ProjectReference Include="..\liquid-glass-windows\src\LiquidGlass.WinUI\LiquidGlass.WinUI.csproj" />
</ItemGroup>
```

### 2. 在 XAML 页面外层包裹 `GlassBackdropLayout`

页面最外层使用 `GlassBackdropLayout` 包裹背景与前景内容，内部的玻璃组件即可自动异步采集真实底图并执行 HLSL 折射与磨砂：

```xml
<Page
    x:Class="MyApp.MainPage"
    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
    xmlns:lg="using:LiquidGlass.WinUI.Core"
    xmlns:lgc="using:LiquidGlass.WinUI.Components">

    <lg:GlassBackdropLayout x:Name="Backdrop" BackdropSource="{x:Bind WallpaperLayer}">
        <!-- 底层背景内容（图片、渐变、网格或滚动内容） -->
        <Image x:Name="WallpaperLayer" Source="ms-appx:///Assets/Wallpaper.jpg" Stretch="UniformToFill" />

        <!-- 前景液态玻璃组件 -->
        <StackPanel HorizontalAlignment="Center" VerticalAlignment="Center" Spacing="16">
            <lgc:GlassCard Width="360">
                <StackPanel Spacing="12">
                    <TextBlock Text="Liquid Glass WinUI" FontSize="20" FontWeight="SemiBold" />
                    <lgc:GlassButton x:Name="DemoButton" Text="Open Dialog" Clicked="OnOpenDialog" />
                </StackPanel>
            </lgc:GlassCard>

            <lgc:GlassAccordion Variant="Pills" />
            <lgc:GlassDateReel x:Name="DateReel" />
        </StackPanel>
    </lg:GlassBackdropLayout>
</Page>
```

> **关于 `BackdropSource` 的最佳实践**：推荐将底层背景视图显式绑定到 `GlassBackdropLayout.BackdropSource`，以彻底避免前景玻璃控件自采反馈。即使未显式指定 `BackdropSource`，只要将背景层放在 `GlassBackdropLayout` 的第一个子节点（`Children[0]`），所有同级前景层及弹窗/通知浮层都会自动优先采集 `Children[0]`。

### 3. 在 C# 中调用弹窗、通知、全局主题与波浪转场

```csharp
using LiquidGlass.WinUI.Core;
using LiquidGlass.WinUI.Components;

// 全局切换深/浅色与默认玻璃材质（Hybrid / Liquid / Clear / Frosted）
GlassConfig.SetTheme(dark: true, surface: GlassSurface.Hybrid);

// 18 Rise — 玻璃弹窗
GlassDialog.Show(
    anchor: DemoButton,
    title: "Save Changes?",
    description: "Your frosted glass settings will apply immediately across the workspace.",
    confirmText: "Save",
    cancelText: "Cancel",
    onConfirm: () => GlassToaster.Of(DemoButton).Show("Saved", "Workspace preferences updated."));

// 20 Arrive — 非模态通知堆栈
GlassToaster.Of(DemoButton).Show(
    title: "Build Succeeded",
    description: "LiquidGlass.WinUI compiled with HLSL refraction.",
    actionLabel: "View",
    onAction: () => { /* open log */ });

// 22 Turn — 全屏色散波浪转场
await GlassSweep.SweepPageAsync(
    anchor: DemoButton,
    direction: GlassSweepDirection.TopToBottom,
    onSwapPage: () => SwitchContentView());
```

## 构建、测试与打包

### 1. 跨平台核心单元测试（macOS / Linux / Windows，.NET 10 SDK）

无需 Windows 环境即可运行弹簧物理、数学函数、12-bit 伽马磨砂模糊与 HLSL 契约校验测试：

```bash
dotnet test tests/LiquidGlass.Core.Tests/LiquidGlass.Core.Tests.csproj -c Release
```

### 2. WinUI 3 库构建与 `AnyCPU` NuGet 打包（Windows 10/11 + .NET 8 SDK）

需要安装 **.NET 8 SDK** 与 **Windows 10/11 SDK (10.0.19041.0+)**：

```powershell
# 构建 x64 / ARM64 Release（RequireCompiledGlassShaders=true 在缺失 fxc.exe 时报错，适合 CI）
dotnet build src/LiquidGlass.WinUI/LiquidGlass.WinUI.csproj -p:Platform=x64 -c Release -p:RequireCompiledGlassShaders=true
dotnet build src/LiquidGlass.WinUI/LiquidGlass.WinUI.csproj -p:Platform=ARM64 -c Release -p:RequireCompiledGlassShaders=true

# 打包为平台无关 AnyCPU NuGet 包（同时生成 .nupkg 与 .snupkg 符号包）
dotnet pack src/LiquidGlass.WinUI/LiquidGlass.WinUI.csproj -p:Platform=AnyCPU -c Release -p:RequireCompiledGlassShaders=true
```

> 说明：MSBuild 目标 `_ResolveGlassHlslPaths` 会按降序自动探测本机已安装的 Windows SDK（`10.0.26100.0` → `10.0.19041.0`），并执行 Win2D 标准的双阶段 `fxc.exe` 编译（`lib_4_0` `D2D_FUNCTION` + `ps_4_0` `D2D_FULL_SHADER` `/setprivate`）将 3 套 `.bin` 字节码嵌入程序集；若未找到 `fxc.exe` 且未开启 `RequireCompiledGlassShaders=true`，库仍可正常构建并在运行时通过 `d3dcompiler_47.dll` 自动编译嵌入的 HLSL 源码。CI 配置见 [`.github/workflows/ci.yml`](.github/workflows/ci.yml)。

## 开源协议

MIT License，完整版权声明（含原作者 bilalgursen、Glass HQ、unzoid、ktiays 及 liquid-glass-android 贡献者）见 [LICENSE](LICENSE)。
