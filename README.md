# SDWModFixes

SMAPI Android 的 **mod 修复插件集**：以独立插件形式分发 mod 兼容性修复，由 SMAPI 启动时从启动器 `ModFixes` 目录自动加载，**无需重编 SMAPI**。

## 插件机制

- **接口**：插件实现 `StardewModdingAPI.Mobile.IMobileFixPlugin`（当前 `ApiVersion = 2` + `Init(IMobileFixRegistry)`），注册表提供 `Monitor` / `CurrentRenderedStep` / `OnRenderedStep` / `GetMod(id)` / `RegisterOnModLoaded` / `RegisterRewriteModAssemblyDef` / `RegisterOnPostModEntry`，以及 v2 新增的 `CreateHarmony` / `RegisterOnCorePatched` / `RegisterOnGameUpdating` / `RegisterGlobalAssemblyRewriter` / `OnLifecycleChanged` / `GetPluginDirectory`
- **加载**：SMAPI 启动时按字母序递归扫描 `ExternalFilesDir/ModFixes/*.dll`；`ApiVersion` 与注册表不匹配的插件显式跳过并警告；`*.dll.disabled` 重命名即禁用
- **目录约定**：每插件一个文件夹 = `DLL + info.json`（可选同目录 `config.json` 自定义参数）；共享依赖库 `SDWModFixes.Shared.dll` 放根目录（非插件，加载器自动忽略）

```
ModFixes/
├─ SpaceCoreFix/
│   ├─ SpaceCoreFix.dll
│   └─ info.json          {"name": "...", "description": "..."}
├─ FarmTypeManagerFix/
├─ ...
└─ SDWModFixes.Shared.dll
```

## 插件清单

| 插件 | 展示名称 | 说明 |
|---|---|---|
| SmartSaveBackup | 智能即时存档与防损保护 | 白天随时保存独立进度，不会覆盖当天早上 6 点的主存档，大退重进更安心。 |
| ScreenKeyOverlay | 屏幕快捷键 | 在游戏画面上显示可自定义的快捷按键，长按图标可拖动位置，方便手机点按打开模组菜单。 |
| TitleExitButton | 主界面退出按钮 | 在主界面右下角语言按钮上方加一个星露谷风格的退出按钮，点击即可安全关闭游戏并返回启动器。 |
| MobileCoopEnhancer | 联机大厅与局域网增强 | 解锁主界面「合作」按钮，支持自动搜索附近局域网房间、输入或粘贴地址直连好友、收藏常用房间、查看与复制房主地址，并提醒双方模组差异。 |
| MenuAutoFit | 电脑端界面自动缩放 | 自动把超出手机屏幕的电脑版模组弹窗缩小居中，方便触控点击，不会被屏幕裁切。 |
| HeavyModPerfFix | 大型模组流畅优化 | 优化自动化机器与小地图村民图标的刷新节奏，减少安装大量模组时的卡顿掉帧。 |
| SpaceCoreFix | 空间核心模组适配（SpaceCore） | 修复空间核心前置模组在手机端容易报错闪退的问题，并加快启动与读档速度。 |
| SveFix | 星露谷扩展适配（SVE） | 修复星露谷扩展大地图在手机端传送后角色朝向错误和地图加载异常的问题。 |
| FarmTypeManagerFix | 刷怪与采集点模组适配（FTM） | 修复扩展地图里的怪物、矿石和采集点在手机端可能引发报错的问题。 |
| FashionSenseModFix | 时尚装扮模组适配（Fashion Sense） | 修复自定义发型服饰装扮界面里应用按钮和滑动条在手机屏上错位点不到的问题。 |
| GenericConfigMenuModFix | 游戏内模组设置界面修复（GMCM） | 修复游戏里打开模组设置菜单时层级错乱、按钮被遮挡点不到的问题。 |
| UnlockableBundlesModFix | 自定义献祭包模组适配 | 修复手机端打开自定义献祭包菜单后背包格子显示错乱的问题。 |

## 构建

前置：

- SMAPI Android 构建输出（`StardewModdingAPI.dll`，含 `IMobileFixPlugin` 接口）
- Harmony 2.4.2（`0Harmony.dll`）
- 游戏 DLL（`StardewValley.dll` / `MonoGame.Framework.dll`，放入 `libs/`，不入库）

```bash
dotnet build -c Release
```

## 安装

- **管理器**：SDWManager → SMAPI 页 → 插件管理 → 右下角 + 号选择 `SDWModFixes.zip`（走启动器 `/install-fix` 通道）
- **手动**：解压 zip 到 `<启动器 files>/ModFixes/`，重启游戏生效

## 编写新插件

1. 新建工程（参考现有插件），引用 `StardewModdingAPI` / `0Harmony`（运行时从共享目录解析，不打包）
2. 实现 `IMobileFixPlugin`，在 `Init` 里通过注册表挂接回调
3. 打包：`<插件名>/<插件名>.dll + info.json`

## 许可证

基于 SMAPI Android 移植版的安卓适配层（LGPL-3.0），代码以 LGPL-3.0 发布。
