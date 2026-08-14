# SDWModFixes

SMAPI Android 的 **mod 修复插件集**：以独立插件形式分发 mod 兼容性修复，由 SMAPI 启动时从启动器 `ModFixes` 目录自动加载，**无需重编 SMAPI**。

## 插件机制

- **接口**：插件实现 `StardewModdingAPI.Mobile.IMobileFixPlugin`（`ApiVersion` + `Init(IMobileFixRegistry)`），注册表提供 `Monitor` / `CurrentRenderedStep` / `OnRenderedStep` / `GetMod(id)` / `RegisterOnModLoaded` / `RegisterRewriteModAssemblyDef` / `RegisterOnPostModEntry`
- **加载**：SMAPI 启动时递归扫描 `ExternalFilesDir/ModFixes/*.dll`；`ApiVersion` 与注册表不匹配的插件显式跳过并警告；`*.dll.disabled` 重命名即禁用
- **目录约定**：每插件一个文件夹 = `DLL + info.json`（管理器读取显示名与描述）；共享依赖库 `SDWModFixes.Shared.dll` 放根目录（非插件，加载器自动忽略）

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

| 插件 | 修复内容 |
|---|---|
| SpaceCoreFix | 禁掉 SpaceCore.GatherLocals（安卓不可用） |
| FarmTypeManagerFix | Monster.findPlayer 空结果修复 + ApplyPatch 拦截 |
| SveFix | TMXL LoadMap 传送后朝向参数修正 |
| GenericConfigMenuModFix | 配置界面渲染阶段重定向（Overlays） |
| UnlockableBundlesModFix | GameMenu.setupMenus 后物品栏页重建 |
| FashionSenseModFix | 捏脸界面 Apply 拦截 + 滑杆输入框对齐 |
| DisableSaveBackup | 禁用游戏内置存档备份，引导 QuickSave |
| ModQuickSaveOptionPage | 选项页插入快存按钮 |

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
