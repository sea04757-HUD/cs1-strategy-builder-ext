using System;
using System.Collections.Generic;
using System.Reflection;
using ICities;

namespace StrategyBuilderExtMod
{
    /// <summary>
    /// Discovers StrategyBridgeMod.BridgeExtensionRegistry via reflection (zero compile-time
    /// dependency) and registers smart zoning & roadside building actions + snapshot section.
    /// </summary>
    public static class BridgeRegistrar
    {
        private const int ExpectedProtocolVersion = 1;
        private static readonly object Sync = new object();
        private static readonly List<string> Tokens = new List<string>();
        private static Type _registryType;
        private static bool _registered;

        public static bool IsRegistered
        {
            get { lock (Sync) { return _registered; } }
        }

        public static bool TryRegister()
        {
            lock (Sync)
            {
                if (_registered) return true;

                Type regType = FindRegistryType();
                if (regType == null) return false;

                FieldInfo verField = regType.GetField("ProtocolVersion", BindingFlags.Public | BindingFlags.Static);
                if (verField == null || !(verField.GetValue(null) is int) || (int)verField.GetValue(null) != ExpectedProtocolVersion)
                {
                    return false;
                }

                MethodInfo regAction = regType.GetMethod(
                    "RegisterAction",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new Type[] { typeof(string), typeof(Func<Dictionary<string, object>, Dictionary<string, object>>) },
                    null);
                MethodInfo regSnap = regType.GetMethod(
                    "RegisterSnapshotSection",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new Type[] { typeof(string), typeof(Func<Dictionary<string, object>>) },
                    null);

                if (regAction == null || regSnap == null) return false;

                _registryType = regType;
                List<string> acquired = new List<string>();
                try
                {
                    Func<Dictionary<string, object>, Dictionary<string, object>> autoZoneHandler =
                        BuilderActions.ExecuteAutoZone;
                    string t1 = regAction.Invoke(null, new object[] { "auto_zone", autoZoneHandler }) as string;
                    if (!string.IsNullOrEmpty(t1)) acquired.Add(t1);

                    Func<Dictionary<string, object>, Dictionary<string, object>> placeHandler =
                        BuilderActions.ExecutePlaceServiceBuilding;
                    string t2 = regAction.Invoke(null, new object[] { "place_service_building", placeHandler }) as string;
                    if (!string.IsNullOrEmpty(t2)) acquired.Add(t2);

                    Func<Dictionary<string, object>, Dictionary<string, object>> previewHandler =
                        BuilderActions.ExecutePreviewZone;
                    string t3 = regAction.Invoke(null, new object[] { "preview_zone", previewHandler }) as string;
                    if (!string.IsNullOrEmpty(t3)) acquired.Add(t3);

                    Func<Dictionary<string, object>, Dictionary<string, object>> catalogHandler =
                        BuilderActions.ExecuteBuildingCatalog;
                    string t4 = regAction.Invoke(null, new object[] { "building_catalog", catalogHandler }) as string;
                    if (!string.IsNullOrEmpty(t4)) acquired.Add(t4);

                    Func<Dictionary<string, object>> snapProvider =
                        BuilderActions.CaptureBuilderSnapshotOnSimThread;
                    string t5 = regSnap.Invoke(null, new object[] { "builder", snapProvider }) as string;
                    if (!string.IsNullOrEmpty(t5)) acquired.Add(t5);

                    if (acquired.Count < 5)
                    {
                        UnregisterTokensLocked(regType, acquired);
                        return false;
                    }

                    Tokens.AddRange(acquired);
                    _registered = true;
                    UnityEngine.Debug.Log("[StrategyBuilderExt] Registered with StrategyBridgeMod core (5 hooks).");
                    return true;
                }
                catch (Exception ex)
                {
                    UnregisterTokensLocked(regType, acquired);
                    UnityEngine.Debug.LogWarning("[StrategyBuilderExt] Registration failed: " + ex.Message);
                    return false;
                }
            }
        }

        public static void UnregisterAll()
        {
            lock (Sync)
            {
                if (_registryType != null && Tokens.Count > 0)
                {
                    UnregisterTokensLocked(_registryType, Tokens);
                }
                Tokens.Clear();
                _registered = false;
                _registryType = null;
            }
        }

        private static void UnregisterTokensLocked(Type regType, List<string> tokens)
        {
            try
            {
                MethodInfo unreg = regType.GetMethod(
                    "Unregister",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new Type[] { typeof(string) },
                    null);
                if (unreg == null) return;
                for (int i = 0; i < tokens.Count; i++)
                {
                    try { unreg.Invoke(null, new object[] { tokens[i] }); } catch { }
                }
            }
            catch
            {
                // Ignore during teardown
            }
        }

        private static Type FindRegistryType()
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType("StrategyBridgeMod.BridgeExtensionRegistry", false);
                if (t != null) return t;
            }
            return null;
        }
    }

    public sealed class BuilderLoadingExtension : LoadingExtensionBase
    {
        public static volatile bool CityLoaded;
        public static volatile int SessionGeneration;

        public override void OnLevelLoaded(LoadMode mode)
        {
            base.OnLevelLoaded(mode);
            if (mode == LoadMode.NewGame || mode == LoadMode.LoadGame || mode == LoadMode.NewGameFromScenario)
            {
                SessionGeneration++;
                CityLoaded = true;
                BridgeRegistrar.TryRegister();
            }
        }

        public override void OnLevelUnloading()
        {
            CityLoaded = false;
            SessionGeneration++;
            BridgeRegistrar.UnregisterAll();
            base.OnLevelUnloading();
        }
    }

    public sealed class BuilderThreadingExtension : ThreadingExtensionBase
    {
        private float _retryTick;
        private int _retryAttempts;
        private int _lastSeenGeneration = -1;
        private const float RetryIntervalSec = 2.0f;
        private const int MaxRetryAttempts = 10;

        public override void OnUpdate(float realTimeDelta, float simulationTimeDelta)
        {
            if (!BuilderLoadingExtension.CityLoaded || !ModInfo.IsEnabled)
            {
                _retryTick = 0f;
                _retryAttempts = 0;
                return;
            }

            int gen = BuilderLoadingExtension.SessionGeneration;
            if (gen != _lastSeenGeneration)
            {
                _lastSeenGeneration = gen;
                _retryTick = 0f;
                _retryAttempts = 0;
            }

            if (!BridgeRegistrar.IsRegistered && _retryAttempts < MaxRetryAttempts)
            {
                _retryTick += realTimeDelta;
                if (_retryTick >= RetryIntervalSec)
                {
                    _retryTick = 0f;
                    _retryAttempts++;
                    BridgeRegistrar.TryRegister();
                }
            }
        }
    }
}
