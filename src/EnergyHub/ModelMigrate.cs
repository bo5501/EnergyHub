using System;
using System.IO;
using HarmonyLib;

namespace EnergyHub
{
    /// <summary>
    /// 模型 id 迁移（0.10.35 兼容，1.21.1）。
    ///
    /// ============ 为什么需要这一段 ============
    ///
    /// 本 MOD 1.20.x 及以前把建筑模型固定在 **666**，依据是「原版模型 664 个、id 1~665，
    /// 所以 666 是第一个空位」。游戏更新后原版模型涨到 **683 个（id 1~684 连续占满）**，
    /// 666 被原版装饰物 `Vegetation/Decoration/Prefabs/decoration-daedalus` 占用：
    ///
    ///   · <see cref="Patch_ModelPreload"/> 会把 666 的 prefabDesc 换成我们的棱镜塔
    ///     → 全世界的这个装饰物都变成枢纽塔；
    ///   · 我们的塔和它共用一张 PrefabDesc → 血量 / 碰撞体 / 残骸全乱，甚至存档读不出来。
    ///
    /// 所以模型 id 挪到 <see cref="C.ModelId"/>（700，安全空位区间 685~747 的中段，留余量）。
    ///
    /// ============ 老存档 / 老蓝图怎么办 ============
    ///
    /// 实体表里的 `EntityData.modelIndex` 是**存进存档**的（`EntityData.Import` 里
    /// `modelIndex = r.ReadInt16()`），而且 `PlanetFactory.AddEntityDataWithComponents` 只在
    /// `modelIndex == 0` 时才用物品的 ModelIndex 覆盖它 —— 也就是说老存档里那批塔会带着 666 读进来，
    /// 模型变成那个装饰物。蓝图同理（`BlueprintBuilding.modelIndex`）。
    ///
    /// 这里在两个「读入」入口后各挂一个 Postfix，把「protoId 是我们的、但 modelIndex 不是当前
    /// ModelId」的记录改回当前值。改的是读入后的内存数据，随后的 AddEntityDataWithComponents /
    /// 蓝图粘贴都会用它，不需要再去动 gpui。
    ///
    /// 注意：只动我们自己那条 protoId，别的建筑一概不碰。
    /// </summary>
    internal static class ModelMigrate
    {
        /// <summary>存档里迁移过的实体数量（日志用，避免每台塔刷一行）。</summary>
        private static int _entityFixed;

        /// <summary>蓝图里迁移过的建筑数量。</summary>
        private static int _blueprintFixed;

        internal static void Report()
        {
            if (_entityFixed > 0)
                Plugin.Log.LogInfo("模型 id 迁移：存档里 " + _entityFixed +
                                   " 台旧枢纽（模型 " + C.LegacyModelId + " → " + C.ModelId + "）已修正");
            if (_blueprintFixed > 0)
                Plugin.Log.LogInfo("模型 id 迁移：蓝图里 " + _blueprintFixed +
                                   " 个旧枢纽（模型 " + C.LegacyModelId + " → " + C.ModelId + "）已修正");
            _entityFixed = 0;
            _blueprintFixed = 0;
        }

        /// <summary>
        /// 存档实体读入。`EntityData` 是结构体，必须用 ref __instance 才能把改动写回 entityPool。
        /// </summary>
        [HarmonyPatch(typeof(EntityData), nameof(EntityData.Import),
            new[] { typeof(Stream), typeof(BinaryReader) })]
        internal static class Patch_EntityModelMigrate
        {
            private static void Postfix(ref EntityData __instance)
            {
                try
                {
                    if (__instance.protoId != (short)C.ItemId)
                        return;
                    if (__instance.modelIndex == (short)C.ModelId)
                        return;

                    __instance.modelIndex = (short)C.ModelId;
                    _entityFixed++;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("模型 id 迁移（实体）失败: " + e.Message);
                }
            }
        }

        /// <summary>蓝图建筑读入（老蓝图里存着旧模型 id）。</summary>
        [HarmonyPatch(typeof(BlueprintBuilding), nameof(BlueprintBuilding.Import))]
        internal static class Patch_BlueprintModelMigrate
        {
            private static void Postfix(BlueprintBuilding __instance)
            {
                try
                {
                    if (__instance == null || __instance.itemId != (short)C.ItemId)
                        return;
                    if (__instance.modelIndex == (short)C.ModelId)
                        return;

                    __instance.modelIndex = (short)C.ModelId;
                    _blueprintFixed++;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("模型 id 迁移（蓝图）失败: " + e.Message);
                }
            }
        }
    }
}
