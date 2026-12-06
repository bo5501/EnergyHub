using System;
using System.Reflection;
using HarmonyLib;

namespace EnergyHub
{
    /// <summary>
    /// 复制器 / 制造窗口「点配方 → 展开配方树」的空引用兜底（1.21.x）。
    ///
    /// 0.10.35 的 <c>UIReplicatorWindow.OnSelectedRecipeChange</c> 里有两处**没判空的硬解引用**：
    /// <code>
    /// ItemProto itemProto3 = LDB.items.Select(recipe.Items[i]);
    /// RecipeProto maincraft = itemProto3.maincraft;      // ← itemProto3 可能为 null
    /// ...
    /// foreach (RecipeProto make in itemProto1.makes)     // ← makes 可能为 null
    /// </code>
    /// 只要某个 MOD 的物品没跑完 <c>ItemProto.Preload</c>（recipes / makes 都是 null），
    /// 玩家在窗口里点一下对应配方，整个 UI 就抛 NullReferenceException，窗口直接卡住。
    ///
    /// 这里在它执行前补一次 <c>ItemProto.FindRecipes()</c>（幂等），并把实在补不回来的
    /// <c>makes</c> 兜底成空表，让别人的 bug 不至于把整个窗口带崩。不改任何游戏逻辑。
    /// </summary>
    [HarmonyPatch(typeof(UIReplicatorWindow), "OnSelectedRecipeChange")]
    internal static class Patch_ReplicatorRecipeGuard
    {
        private static readonly FieldInfo SelectedField =
            AccessTools.Field(typeof(UIReplicatorWindow), "selectedRecipe");

        private static readonly MethodInfo FindRecipes =
            AccessTools.Method(typeof(ItemProto), "FindRecipes");

        private static bool _warned;

        private static void Prefix(UIReplicatorWindow __instance)
        {
            try
            {
                if (SelectedField == null || FindRecipes == null)
                    return;

                RecipeProto recipe = SelectedField.GetValue(__instance) as RecipeProto;
                if (recipe == null)
                    return;

                // 产物那一侧（崩溃点 2：itemProto1.makes）
                int[] results = recipe.Results;
                if (results != null)
                {
                    for (int i = 0; i < results.Length && i < 2; i++)
                        Ensure(results[i]);
                }

                // 原料那一侧（崩溃点 1：itemProto3.maincraft）
                int[] items = recipe.Items;
                if (items != null)
                {
                    for (int i = 0; i < items.Length; i++)
                        Ensure(items[i]);
                }
            }
            catch (Exception e)
            {
                if (!_warned)
                {
                    _warned = true;
                    Plugin.Log.LogWarning("配方树兜底失败: " + e.Message);
                }
            }
        }

        /// <summary>把某物品的 recipes / makes 补成非 null（幂等，正常物品直接返回）。</summary>
        private static void Ensure(int itemId)
        {
            if (itemId <= 0)
                return;

            ItemProto p = LDB.items != null ? LDB.items.Select(itemId) : null;
            if (p == null)
                return;

            // recipes == null = 这个物品根本没跑过 Preload，FindRecipes 会把三张表一起建好
            if (p.recipes == null)
            {
                try { FindRecipes.Invoke(p, null); }
                catch { }
                return;      // 由 FindRecipes 自己填 makes
            }

            // recipes 在、makes 不在（Preload 半途失败）时 FindRecipes 会直接 return，
            // 只能兜底成空表：先在原版 UI 里把「上游配方」那一排留空，好过整个窗口崩掉。
            if (p.makes == null)
            {
                p.makes = new System.Collections.Generic.List<RecipeProto>(4);
                if (!_warned)
                {
                    _warned = true;
                    Plugin.Log.LogWarning("物品「" + p.name + "#" + itemId +
                                          "」的 makes 为空（该物品所属 MOD 没跑完 Preload），已兜底成空表");
                }
            }
        }
    }
}
