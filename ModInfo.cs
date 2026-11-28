using System;
using System.Collections.Generic;
using ICities;

namespace StrategyBuilderExtMod
{
    public sealed class ModInfo : IUserMod
    {
        public const string VersionString = "1.0.0-builder";
        public static volatile bool IsEnabled = true;

        private static int _defaultCells = 80;

        public string Name
        {
            get { return "Strategy Smart Builder & Zoning Extension"; }
        }

        public string Description
        {
            get { return "Zero-Harmony smart zoning (enclosed grids, pollution isolation, no mixed blocks) & roadside service auto-placer. Works standalone or with Strategy Bridge Mod."; }
        }

        public void OnEnabled()
        {
            IsEnabled = true;
        }

        public void OnDisabled()
        {
            IsEnabled = false;
            BridgeRegistrar.UnregisterAll();
        }

        public void OnSettingsUI(UIHelperBase helper)
        {
            UIHelperBase cfgGroup = helper.AddGroup("单次划区格数设置 / Default Zoning Cells");
            cfgGroup.AddSlider(
                "单次智能划区格数（16 格约等于 1 栋 4x4 建筑）",
                16f,
                320f,
                16f,
                (float)_defaultCells,
                delegate(float val)
                {
                    _defaultCells = Math.Max(16, Math.Min(400, (int)val));
                });

            UIHelperBase zoneGroup = helper.AddGroup("一键智能划区（进入城市后可用）/ Smart Auto-Zone (In-Game)");
            zoneGroup.AddButton("划定低密度住宅 (Low Residential)", delegate() { TriggerAutoZone("res_low"); });
            zoneGroup.AddButton("划定高密度住宅 (High Residential)", delegate() { TriggerAutoZone("res_high"); });
            zoneGroup.AddButton("划定低密度商业 (Low Commercial)", delegate() { TriggerAutoZone("com_low"); });
            zoneGroup.AddButton("划定高密度商业 (High Commercial)", delegate() { TriggerAutoZone("com_high"); });
            zoneGroup.AddButton("划定工业区 (Industrial)", delegate() { TriggerAutoZone("industrial"); });
            zoneGroup.AddButton("划定办公区 (Office)", delegate() { TriggerAutoZone("office"); });

            UIHelperBase buildGroup = helper.AddGroup("一键路边公共设施建造（进入城市后可用）/ Auto-Place Roadside Services");
            buildGroup.AddButton("自动找位建造：小型消防站 (Fire House)", delegate() { TriggerPlaceService("fire_station"); });
            buildGroup.AddButton("自动找位建造：小型警察局 (Police Station)", delegate() { TriggerPlaceService("police_station"); });
            buildGroup.AddButton("自动找位建造：诊所 (Clinic)", delegate() { TriggerPlaceService("clinic"); });
            buildGroup.AddButton("自动找位建造：小学 (Elementary School)", delegate() { TriggerPlaceService("elementary_school"); });
            buildGroup.AddButton("自动找位建造：火葬场 (Crematorium)", delegate() { TriggerPlaceService("crematorium"); });
            buildGroup.AddButton("自动找位建造：城市公园 (Park)", delegate() { TriggerPlaceService("park"); });
            buildGroup.AddButton("自动找位建造：路边发电厂 (Power Plant)", delegate() { TriggerPlaceService("power_plant"); });
        }

        private static void TriggerAutoZone(string zone)
        {
            if (!IsEnabled || !BuilderLoadingExtension.CityLoaded)
            {
                UnityEngine.Debug.Log("[StrategyBuilderExt] Auto-zone skipped: load a city first.");
                return;
            }
            SimulationManager sim = SimulationManager.instance;
            if (sim == null) return;

            int cells = _defaultCells;
            int capturedGen = BuilderLoadingExtension.SessionGeneration;
            sim.AddAction(delegate()
            {
                try
                {
                    if (!IsEnabled || !BuilderLoadingExtension.CityLoaded || BuilderLoadingExtension.SessionGeneration != capturedGen) return;
                    Dictionary<string, object> args = new Dictionary<string, object>();
                    args["zone"] = zone;
                    args["districtId"] = 0;
                    args["cells"] = cells;
                    Dictionary<string, object> res = BuilderActions.ExecuteAutoZone(args);
                    if (res != null && res.ContainsKey("message"))
                    {
                        UnityEngine.Debug.Log("[StrategyBuilderExt] " + res["message"]);
                    }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning("[StrategyBuilderExt] Auto-zone failed: " + ex.Message);
                }
            });
        }

        private static void TriggerPlaceService(string serviceKey)
        {
            if (!IsEnabled || !BuilderLoadingExtension.CityLoaded)
            {
                UnityEngine.Debug.Log("[StrategyBuilderExt] Place service skipped: load a city first.");
                return;
            }
            SimulationManager sim = SimulationManager.instance;
            if (sim == null) return;

            int capturedGen = BuilderLoadingExtension.SessionGeneration;
            sim.AddAction(delegate()
            {
                try
                {
                    if (!IsEnabled || !BuilderLoadingExtension.CityLoaded || BuilderLoadingExtension.SessionGeneration != capturedGen) return;
                    Dictionary<string, object> args = new Dictionary<string, object>();
                    args["serviceKey"] = serviceKey;
                    args["districtId"] = 0;
                    Dictionary<string, object> res = BuilderActions.ExecutePlaceServiceBuilding(args);
                    if (res != null && res.ContainsKey("message"))
                    {
                        UnityEngine.Debug.Log("[StrategyBuilderExt] " + res["message"]);
                    }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning("[StrategyBuilderExt] Place service failed: " + ex.Message);
                }
            });
        }
    }
}
