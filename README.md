# Strategy Smart Builder & Zoning Extension (`StrategyBuilderExtMod`)

《城市：天际线》一代（CS1）独立可选的**零 Harmony 智能划区与路边设施自动建造扩展 Mod**。

## 核心特性
- **零 Harmony、零前置依赖**：不修改任何游戏方法字节码，可完全独立运行。
- **游戏内原生选项面板（`OnSettingsUI`）**：无需外部工具即可在游戏选项中设置单次格数并一键智能划区或自动找位建造常见公共设施。
- **智能划区（`ZonePlanner`）**：
  - 优先在四向围合内街区连续划区，避免把外围荒野路边划得零碎；
  - 严格防混杂隔离与 120m 工业/住宅防污染缓冲；
  - 内置 128m 2D 空间网格加速，大城零卡顿。
- **路边设施与伟大工程自动建造（`BuildingPlacer`）**：
  - 支持 14 类快捷市政设施及全量原版/DLC/伟大工程（精确 `prefabName`，唯一建筑防重）；
  - 遵循原版里程碑解锁、造价、污染分区倾向（污染类靠工业区、民生类靠住宅区）与碰撞校验；
  - 内置 `80ms / 250次 CheckBuildPosition` 协作预算防卡死。
- **零耦合接入 AI 策略指挥台**：当检测到核心 Mod `StrategyBridgeMod` 时，通过软反射自动注册 `builder` 快照段及 `auto_zone` / `place_service_building` / `preview_zone` / `building_catalog` 能力；未安装核心 Mod 时完全静默独立运行。

## 编译与部署
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Deploy
```
编译产物将自动部署至 `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\StrategyBuilderExtMod\StrategyBuilderExtMod.dll`。
