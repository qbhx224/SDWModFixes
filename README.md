# SDWModFixes

面向 [**ReSDW Launcher**](https://github.com/qbhx224/ReSDW-Launcher) 与 [**SMAPI-Android**](https://github.com/qbhx224/SMAPI-Android) 的移动端 **兼容性补丁集**：以独立插件形式按需分发模组适配与手机体验增强，由 SMAPI 启动时从启动器 `ModFixes/` 目录自动加载，**无需重编 SMAPI**。

- **主项目与问题反馈**：[`qbhx224/ReSDW-Launcher`](https://github.com/qbhx224/ReSDW-Launcher)（欢迎在 [Issues](https://github.com/qbhx224/ReSDW-Launcher/issues) 反馈适配问题）
- **在线分发仓库**：[`qbhx224/resdw-registry`](https://github.com/qbhx224/resdw-registry)

---

## 安装与使用（玩家指南）

1. 打开 **「ReSDW Launcher → SMAPI → 兼容性补丁 → 在线下载中心」**，按分类筛选或搜索所需补丁，点击右侧的「下载」（或使用顶部一键全部安装）；安装或修改开关后重新启动游戏生效。
2. **注意事项**：
   - 修复类补丁**不包含模组本体**。例如想玩 SVE 扩展，请先安装 SVE 本体及其前置 Mod，再按需安装 `SveFix`；只装修复补丁不会增加 SVE 地图。
   - **独立增强类补丁**（如「智能存档」、「屏幕快捷键」、「主界面退出按钮」、「模组界面自动缩放」、「多人联机增强」）可按个人喜好自由选用。
   - 使用启动器 **异地联机（Beta）** 时，房主与队友均需安装并启用 `MobileCoopEnhancer`（`2.1.0` 及以上版本），并在其插件设置中开启异地联机开关；组网成功后房主在游戏「合作」页开房、队友在「加入」页进入。

---

## 兼容性补丁清单

所有补丁均提供简体中文、繁體中文和 English 说明；支持配置的补丁会自动渲染配置表单，屏幕快捷键使用专用横屏编辑器（详见各目录 `info.json`）。

| 插件 ID | 展示名称 | 当前版本 | 功能说明 |
|---|---|---|---|
| `SmartSaveBackup` | 智能存档 | `2.0.5` | 白天探索、下矿随时保存独立快存，不覆盖当天早上 6 点主存档，大退重进更安心。 |
| `ScreenKeyOverlay` | 屏幕快捷键 | `2.2.6` | 在游戏画面叠加可自定义虚拟按键，支持与模组方案 1:1 联动、横屏编辑器排布、打开菜单自动收起与 GMCM 同步。 |
| `VirtualJoypadEnhancer` | 虚拟轮盘增强 | `1.0.2` | 重制原版虚拟摇杆与 A/B 键：支持浮动/固定双模式、现代圆盘/8向十字外观、多指防断触、右 A 键 4 向指定方向与 360° 弹弓瞄准、智能上下文切工具，以及可一键切换的摇杆共存虚拟鼠标光标。 |
| `TitleExitButton` | 主界面退出按钮 | `2.0.2` | 在标题界面右下角增加星露谷风格退出按钮，一键安全关闭游戏并返回启动器。 |
| `MobileCoopEnhancer` | 多人联机增强 | `2.1.2` | 解锁主界面「合作」按钮，支持局域网自动发现、粘贴地址直连、收藏房间、实时延迟显示、Mod 一致性检查与异地联机房间接入。 |
| `MenuAutoFit` | 模组界面自动缩放 | `2.0.8` | 自动将超出手机屏幕的电脑版模组弹窗等比缩进屏幕居中，改善触控可点性。 |
| `HeavyModPerfFix` | 重型模组优化 | `2.2.3` | 优化 Automate 分批刷新与小地图/进度条高频计算，过夜或退回标题页时自动释放闲置贴图内存。 |
| `MobileModUiFix` | Mod 界面触控与键盘适配 | `1.3.8` | 为第三方模组搜索框/命名框（含自定义子类）补全软键盘，桥接系统剪贴板，为滚轮菜单补触控滑动并适配 Alternative Textures 工具（防劫持工具栏、画笔/喷漆罐长按右键），支持原版表情轮盘长按自定义与弹窗居中适配，为缺少返回按钮的界面补上原生按钮，放大剧情跳过按钮并修复部分绘图兼容问题。 |
| `LookupAnythingFix` | LookupAnything 手机适配 | `1.0.4` | 修正 `LookupAnything` 手机搜索键盘与页面裁剪，支持上下滑动与按键点选查询（长按地图查询默认关闭以免干扰砍树/蓄力）。 |
| `GenericConfigMenuModFix` | 模组设置菜单修复（GMCM） | `2.0.3` | 修复 GMCM 手机端界面遮挡与按钮失灵，解除按键绑定隐藏限制并提供触屏选键面板。 |
| `CjbItemSpawnerFix` | CJB 物品生成手机适配 | `2.0.4` | 完整显示 36 格物品栏，修正翻页箭头与搜索键盘，支持物品栏上下滑动翻页。 |
| `SpaceCoreFix` | 太空核心修复（SpaceCore） | `2.2.2` | 原生兼容官方原版与社区改版 SpaceCore，修复安卓端补丁加载、存档序列化与技能增益兼容问题。 |
| `SveFix` | 星露谷扩展修复（SVE） | `2.0.4` | 修复 SVE 扩展地图传送朝向/切图异常与铁匠铺环境音效未初始化空引用报错。 |
| `FarmTypeManagerFix` | 刷怪与采集修复（FTM） | `2.1.3` | 修复扩展地图刷怪、矿石和采集点报错，减轻单人怪物寻路卡顿并跳过未变更配置写盘。 |
| `FashionSenseModFix` | 时尚装扮界面修复（Fashion Sense） | `2.0.4` | 修复手机端换装界面按钮失灵、滑块数字错位及套装命名确定按钮刷新问题。 |
| `UnlockableBundlesModFix` | 自定义献祭包修复（Unlockable Bundles） | `2.0.3` | 修复手机端打开自定义献祭包界面后背包格子与整理按钮显示错乱的问题。 |
| `SunberryVillageFix` | Sunberry Village 修复 | `1.0.2` | 修复安卓 Mono 运行时提前触发 `TarotManager` 静态构造导致 `BuffIcons` 未注册即加载崩溃的问题。 |
| `MobilePhoneFix` | 手机模组适配 | `1.0.2` | 将手机图标停靠在任务按钮左侧，固定界面尺寸并修正地图缩放后的点击与拖动判定。 |
| `HarvestWithScytheFix` | 镰刀收割修复（Harvest With Scythe） | `2.0.2` | 修复安卓版采集交互字节码偏移导致的启动报错，使镰刀收割与采集判定正常生效。 |
| `SelphModsFix` | 额外机器与动物配置修复 | `1.0.2` | 修复安卓版合成页与畜棚交互字节码差异导致的报错，适配 `ExtraMachineConfig` 与 `ExtraAnimalConfig`。 |
| `CustomMuseumFrameworkFix` | 自定义博物馆框架修复（CMF） | `1.0.1` | 修复手机版博物馆与失落之书界面字节码差异，适配 `Custom Museum Framework`（`Spiderbuttons.CMF`）。 |
| `WearMoreRingsFix` | 更多戒指修复（Wear More Rings） | `1.0.0` | 原生适配原版 PC 更多戒指与双饰品栏，提供独立像素风扩展戒指抽屉且不遮挡后期饰品栏。 |
| `CustomBackpackFix` | 自定义背包框架修复（CBF） | `1.0.2` | 适配 `Custom Backpack Framework` 及 `Pack Collection` 等扩展背包包，提供 36 格分页滚动与柜台贴图显示。 |
| `SdvRadianceFix` | 光影模组移动优化（SDV-Radiance） | `2.0.0` | 为原版 `SDV-Radiance` 注入移动版着色器、TBDR 带宽与选择性 fp16 优化、水面倒影节流、三档 GPU 自动分级与内存上限保护，修复切后台黑屏与 Soft4x 贴图错位。 |

> 公共依赖库：`SDWModFixes.Shared.dll`（`Shared/`，当前 `2.0.4`）存放于 `ModFixes/` 根目录，由启动器自动同步，供各补丁共享辅助逻辑。

---

## 插件机制与开发构建

### 加载约定
- **接口契约**：实现 `StardewModdingAPI.Mobile.IMobileFixPlugin`（当前 `ApiVersion = 2` + `Init(IMobileFixRegistry)`）。
- **扫描规则**：SMAPI 启动时按字母序递归扫描 `ExternalFilesDir/ModFixes/*.dll`；`SDWModFixes.Shared.dll` 作为共享库提供公共依赖，不作为独立插件初始化；扫描器会自动跳过备份子目录，重命名为 `*.dll.disabled` 即禁用。
- **目录结构**：每插件独立子目录 `<PluginId>/<PluginId>.dll` + `info.json`（可选同目录 `config.json`）。

### 本地构建目录约定（见 [`Directory.Build.props`](Directory.Build.props)）
默认将 `SMAPI-Android` 与 `SDWModFixes` 置于同一父目录下，并准备游戏本体引用 DLL（不入库）：

```text
<workspace>/
├── SMAPI-Android/
│   └── src/SMAPI/bin/Android Release/
│       ├── StardewModdingAPI.dll
│       └── 0Harmony.dll
└── SDWModFixes/
    ├── libs/                       # 编译期引用，不入库
    │   ├── StardewValley.dll
    │   └── MonoGame.Framework.dll
    ├── Shared/
    ├── <PluginId>/
    └── SDWModFixes.sln
```

```bash
dotnet build SDWModFixes.sln -c Release
```

### 编写新插件
1. 参考现有插件新建工程，公共引用由 `Directory.Build.props` 自动注入（`Private=false`，运行时由共享目录解析，不打入插件包）。
2. 在插件目录提供 `info.json`（`Directory.Build.props` 会自动读取其中的 `version` 字段同步到程序集 `Version` / `FileVersion`）。
3. 打包为 `<PluginId>-<Version>.zip`，内部保持 `<PluginId>/<PluginId>.dll` 与 `<PluginId>/info.json` 单层包装结构。

---

## 许可证

基于 SMAPI Android 移植版的安卓适配层（LGPL-3.0），本项目源代码采用 **GNU Lesser General Public License v3.0（LGPL-3.0）** 发布，完整条款见 [LICENSE](./LICENSE) 及其引用的 [COPYING](./COPYING)（GNU GPLv3）。
