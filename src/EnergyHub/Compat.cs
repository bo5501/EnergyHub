using System;
using System.Reflection;
using BepInEx.Bootstrap;

namespace EnergyHub
{
    /// <summary>
    /// 当前处于哪一种兼容模式。创世之书与星环是同一套框架的两个分支，
    /// 二者互斥（同时加载会直接冲突报错），所以这里只有「三选一」+ 一个异常态。
    /// </summary>
    public enum CompatMode
    {
        /// <summary>原版：两个都没加载，一切按原版逻辑走。</summary>
        Vanilla = 0,

        /// <summary>创世之书（ProjectGenesis）：保留原版物品 id，重排配方体系与科技树。</summary>
        Genesis = 1,

        /// <summary>星环（ProjectOrbitalRing）：重排了蓄电器 / 信息矩阵 id，处理器改名为芯片。</summary>
        OrbitalRing = 2,

        /// <summary>检测到两个都在（正常不可能，二者互斥），按星环模式跑并告警。</summary>
        Conflict = 3,
    }

    /// <summary>
    /// 运行环境探测与按 MOD 分发的兼容层（1.21.x）。
    ///
    /// 原则：**只在对应 MOD 真的加载了的时候，才走它的专属代码**。
    ///   · 没装创世之书 / 星环 → 本 MOD 完全按原版跑，不做任何 id 猜测、不加任何名字旁路；
    ///   · 装了创世之书（ProjectGenesis）→ 才启用「创世模式」适配（保留原版物品 id、科技树锚点注记）；
    ///   · 装了星环（ProjectOrbitalRing）→ 才启用「星环模式」适配（蓄电器 6218 / 信息矩阵 6278 /
    ///     处理器改名芯片 1303）。
    /// 二者互斥（同一套框架的两个分支，同时装会冲突），用 <see cref="Mode"/> 取当前模式即可。
    ///
    /// 探测走两条独立证据，任一命中即算已加载：
    ///   1. BepInEx <see cref="Chainloader.PluginInfos"/>：只有「真的被加载起来的插件」才会在里面
    ///      （r2modman 里禁用就不在），这是「加载」最权威的信号；
    ///   2. <see cref="AppDomain.GetAssemblies"/> 里的程序集名：兜住「加载了但没注册进 Chainloader」
    ///      和「探测时机早于它初始化」两种漏判。
    ///
    /// 时序：本 MOD 的 Awake 常常早于创世/星环的 Awake，所以**负面结果不永久缓存**——
    /// 在 <see cref="Seal"/>（LDB 就绪、所有插件都加载完）之前允许重扫，之后锁定。正面结果一命中就永久缓存。
    /// </summary>
    public static class Compat
    {
        // ---- 目标 MOD 的身份 ----
        // GUID 取自各自源码：ProjectGenesis.cs / ProjectOrbitalRing.cs 的 MODGUID；
        // 程序集名取自 Thunderstore 包内的 dll 文件名。
        private const string GenesisGuid = "org.LoShin.GenesisBook";
        private const string GenesisAsm = "ProjectGenesis";
        private const string GenesisName = "创世之书";

        private const string OrbitalGuid = "org.ProfessorCat305.OrbitalRing";
        private const string OrbitalAsm = "ProjectOrbitalRing";
        private const string OrbitalName = "星环";

        private static int _genesis = -1;      // -1 未知 / 0 没加载 / 1 加载
        private static int _orbital = -1;
        private static int _lastScanTick = -100000;
        private static bool _sealed;
        private static bool _done;

        /// <summary>负面结果的重扫间隔（毫秒）。只在 Seal 之前有意义。</summary>
        private const int RescanMs = 1000;

        // ---------------- 探测 ----------------

        /// <summary>是否装了创世之书（ProjectGenesis）。</summary>
        public static bool HasGenesis
        {
            get
            {
                if (_genesis < 0)
                    _genesis = Probe(GenesisGuid, GenesisAsm) ? 1 : 0;
                return _genesis == 1;
            }
        }

        /// <summary>是否装了星环（ProjectOrbitalRing）。</summary>
        public static bool HasOrbitalRing
        {
            get
            {
                if (_orbital < 0)
                    _orbital = Probe(OrbitalGuid, OrbitalAsm) ? 1 : 0;
                return _orbital == 1;
            }
        }

        /// <summary>
        /// 是否装了「会把模型/科技数组扩到 1024」的大型 MOD（创世 / 星环）。
        /// 两者都 Transpiler 改 <c>ModelProtoSet.OnAfterDeserialize</c>，本 MOD 的数组修正要对齐它们。
        /// </summary>
        public static bool BigMod
        {
            get { return HasGenesis || HasOrbitalRing; }
        }

        /// <summary>
        /// 当前环境模式。创世 / 星环互斥，按「星环优先」裁决：
        /// 万一两个都探到（环境已经异常了，正常不可能），按星环模式跑并在 <see cref="Check"/> 里告警。
        /// </summary>
        public static CompatMode Mode
        {
            get
            {
                bool g = HasGenesis;
                bool o = HasOrbitalRing;
                if (g && o) return CompatMode.Conflict;
                if (o) return CompatMode.OrbitalRing;
                if (g) return CompatMode.Genesis;
                return CompatMode.Vanilla;
            }
        }

        /// <summary>是否处于星环环境（含「两个都探到」的异常态，按星环处理）。</summary>
        public static bool IsOrbitalRing
        {
            get { return Mode == CompatMode.OrbitalRing || Mode == CompatMode.Conflict; }
        }

        /// <summary>是否处于创世环境（异常态下不算，交给 <see cref="IsOrbitalRing"/>）。</summary>
        public static bool IsGenesis
        {
            get { return Mode == CompatMode.Genesis; }
        }

        /// <summary>探测结果是否已锁定（LDB 就绪后锁定，此后不再重扫）。</summary>
        public static bool Sealed
        {
            get { return _sealed; }
        }

        /// <summary>
        /// 锁定探测结果。必须在「所有插件都加载完、LDB 也就绪」之后调用一次
        /// （Plugin 里在 LDBTool 建表之后、跑 <see cref="Check"/> 之前调）。
        /// </summary>
        public static void Seal()
        {
            Refresh();
            _sealed = true;
        }

        /// <summary>丢掉缓存重扫（Seal 之后也允许，用于日志排障）。</summary>
        public static void Refresh()
        {
            _genesis = Probe(GenesisGuid, GenesisAsm) ? 1 : 0;
            _orbital = Probe(OrbitalGuid, OrbitalAsm) ? 1 : 0;
            _lastScanTick = Environment.TickCount;
        }

        /// <summary>
        /// 负面结果的懒重扫：Seal 之前最多每 <see cref="RescanMs"/> 毫秒重探一次，
        /// 因为本 MOD 的 Awake 常常早于创世/星环的 Awake。
        /// </summary>
        public static void Tick()
        {
            if (_sealed || (_genesis == 1 && _orbital == 1))
                return;
            int now = Environment.TickCount;
            if (now - _lastScanTick < RescanMs)
                return;
            _lastScanTick = now;
            if (_genesis < 0)
                _genesis = Probe(GenesisGuid, GenesisAsm) ? 1 : 0;
            if (_orbital < 0)
                _orbital = Probe(OrbitalGuid, OrbitalAsm) ? 1 : 0;
        }

        /// <summary>两条独立证据：Chainloader 注册 + AppDomain 程序集。</summary>
        private static bool Probe(string guid, string asmName)
        {
            return PluginRegistered(guid) || AssemblyLoaded(asmName);
        }

        private static bool PluginRegistered(string guid)
        {
            try
            {
                var infos = Chainloader.PluginInfos;
                if (infos == null || infos.Count == 0)
                    return false;
                if (infos.ContainsKey(guid))
                    return true;
                // GUID 被作者加了版本号后缀时的兜底：按前缀比
                foreach (var kv in infos)
                {
                    string k = kv.Key;
                    if (k != null && k.StartsWith(guid, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // Chainloader 还没初始化完 —— 当成「还不知道」，交给 Tick 重试
            }
            return false;
        }

        private static bool AssemblyLoaded(string name)
        {
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    if (asms[i] != null && asms[i].GetName().Name == name)
                        return true;
                }
            }
            catch { }
            return false;
        }

        // ---------------- 当前环境的「叫法」 ----------------

        /// <summary>给日志用的一句话环境描述。</summary>
        public static string Describe()
        {
            switch (Mode)
            {
                case CompatMode.Genesis:
                    return GenesisName + "（" + GenesisGuid + "）";
                case CompatMode.OrbitalRing:
                    return OrbitalName + "（" + OrbitalGuid + "）";
                case CompatMode.Conflict:
                    // 创世 / 星环 是同一套框架的两个分支，同时加载必然冲突，
                    // 游戏本身会先报错；能走到这里说明环境已经不正常了。
                    return "【异常】" + GenesisName + " 与 " + OrbitalName +
                           " 同时被加载（二者互斥，正常不会共存）→ 按" + OrbitalName + "模式处理";
                default:
                    return "原版（未检测到" + GenesisName + " / " + OrbitalName + "）";
            }
        }

        /// <summary>
        /// 原版物品 id → 当前环境的实际 id。
        ///
        /// 创世之书保留原版 id，只有星环重排了一批：蓄电器 2206→6218、信息矩阵 6004→6278。
        /// **只有星环加载时**才做映射，其它情况原样返回 —— 这就是「对应 MOD 才走对应代码」。
        /// 传 0 当原版 id 时，等于「只在该 MOD 加载时才要这个 id」，用来给已知 id 做前置骨架。
        /// </summary>
        public static int ItemId(int vanillaId, int orbitalRingId)
        {
            return IsOrbitalRing && orbitalRingId > 0 ? orbitalRingId : vanillaId;
        }

        // ---------------- 环境自检 ----------------

        /// <summary>
        /// LDB 就绪后跑一次。原版基线每次都查；创世 / 星环的专属检查只在对应 MOD 加载时才跑。
        /// 结果只打日志（不弹窗、不改行为），出问题时一眼能看出是环境问题还是本 MOD 的问题。
        /// </summary>
        public static void Check()
        {
            if (_done)
                return;

            try
            {
                if (LDB.items == null || LDB.items.dataArray == null || LDB.items.dataArray.Length == 0)
                    return;
            }
            catch
            {
                return;
            }

            _done = true;
            if (!_sealed)
                Seal();      // 能走到这里说明 LDB 已就绪，所有插件必然都加载完了，可以锁结果

            try
            {
                Plugin.Log.LogInfo("=== 兼容自检 ===");
                Plugin.Log.LogInfo("  环境: " + Describe());

                // ---- 原版基线：这些跟 MOD 无关，任何环境都要有 ----
                CheckItem("建筑物品", C.ItemId);
                CheckItem("配方原料-蓄电器", ItemId(2206, 6218));
                CheckItem("研究材料-引力矩阵", Items.GravitonMatrix);
                CheckItem("传能耗材-信息矩阵", Items.InformationMatrix);

                // ---- 只有装了对应 MOD 才跑的分段（二者互斥，只跑一支） ----
                switch (Mode)
                {
                    case CompatMode.Genesis:
                        CheckGenesis();
                        break;
                    case CompatMode.OrbitalRing:
                        CheckOrbitalRing();
                        break;
                    case CompatMode.Conflict:
                        Plugin.Log.LogWarning("  创世之书与星环同时被加载：二者是同一套框架的两个分支，互斥，" +
                                              "正常环境不会出现。本次按星环模式继续，若游戏行为异常请只保留其中一个。");
                        CheckOrbitalRing();
                        break;
                    default:
                        Plugin.Log.LogInfo("  创世之书 / 星环: 均未加载 → 跳过两者的专属适配（按原版逻辑运行）");
                        break;
                }

                // ---- 科技节点（跟 MOD 无关，但提示文案要区分环境） ----
                // 1.16.0：科技节点改成「Awake 交给 LDBTool → 建表后定位置」两步，
                // 自检通常跑在两步之间，此时还没就位是正常的，别吓人。
                if (!Tech.LaidOut)
                    Plugin.Log.LogInfo("  科技节点: 已提交注册，等 LDB 建表后再定位置（属正常流程）");
                else if (!TechExists())
                    Plugin.Log.LogWarning("  科技节点注册失败（科技树里会找不到本 MOD），请把上面的日志发给作者");
                else if (!string.IsNullOrEmpty(Tech.AnchorNote))
                    Plugin.Log.LogInfo("  科技节点锚点: " + Tech.AnchorNote + "（" + NodeName() + "环境）");

                Plugin.Log.LogInfo("================");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("兼容自检失败: " + e.Message);
            }
        }

        /// <summary>科技节点文案用的环境名（原版 / 创世 / 星环）。</summary>
        private static string NodeName()
        {
            switch (Mode)
            {
                case CompatMode.Genesis: return GenesisName;
                case CompatMode.OrbitalRing: return OrbitalName;
                case CompatMode.Conflict: return OrbitalName + "+" + GenesisName;
                default: return "原版";
            }
        }

        /// <summary>创世之书专属：它保留原版物品 id，但把配方体系与科技树整表重排。</summary>
        private static void CheckGenesis()
        {
            Plugin.Log.LogInfo("  创世之书: 已加载 → 启用【创世模式】适配" +
                               "（保留原版物品 id 2206/2209/6004/6005；科技树用它自己的负坐标布局）");
            CheckItem("射线接收站", 2208);
            CheckItem("能量枢纽", 2209);

            // 创世把「能量枢纽」科技改名成「T星际电力运输」，坐标仍是 (21,-3)；
            // 这里只提示，真正定位走「物品 → isPowerExchanger → 配方 → 科技」的数据链。
            TechProto src = Tech.Source;
            if (src != null)
            {
                Plugin.Log.LogInfo("  创世之书: 锚点科技 #" + src.ID + "「" + src.name +
                                   "」坐标=(" + src.Position.x.ToString("0") + "," + src.Position.y.ToString("0") +
                                   ")，本节点按它的右下格摆放");
            }
            else if (Tech.LaidOut)
            {
                Plugin.Log.LogWarning("  创世之书: 没认出锚点科技，本节点可能挂错分支");
            }
        }

        /// <summary>
        /// 星环专属：它是创世的分支，重排了蓄电器 / 信息矩阵的 id，还把「处理器」改名成「芯片」。
        /// 这些映射只在星环加载时才启用（见 <see cref="ItemId"/> 与 Protos.ResolveRecipeItems）。
        /// </summary>
        private static void CheckOrbitalRing()
        {
            Plugin.Log.LogInfo("  星环: 已加载 → 启用【星环模式】适配" +
                               "（蓄电器 2206→6218、信息矩阵 6004→6278、配方「处理器」→「芯片」1303）");

            CheckItemMapped("蓄电器", 2206, 6218);
            CheckItemMapped("信息矩阵", 6004, 6278);
            CheckItem("处理器（星环里叫芯片）", 1303);
            CheckItem("能量枢纽", 2209);
            CheckItem("射线接收站", 2208);
        }

        private static void CheckItemMapped(string label, int vanillaId, int orbitalRingId)
        {
            int id = ItemId(vanillaId, orbitalRingId);
            CheckItem(label, id);
        }

        private static void CheckItem(string label, int id)
        {
            try
            {
                ItemProto p = id > 0 ? LDB.items.Select(id) : null;
                if (p == null)
                {
                    Plugin.Log.LogWarning("  " + label + "（id=" + id + "）在当前环境里不存在" +
                                          "——相关功能会不可用，通常是配方体系被其它大型 MOD 改写过");
                    return;
                }

                Plugin.Log.LogInfo("  " + label + ": " + p.name + " (id=" + id + ")");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("  " + label + " 校验异常: " + e.Message);
            }
        }

        private static bool TechExists()
        {
            try
            {
                return C.TechId > 0 && LDB.techs != null && LDB.techs.Select(C.TechId) != null;
            }
            catch
            {
                return false;
            }
        }
    }
}
