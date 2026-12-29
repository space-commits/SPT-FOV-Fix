using EFT.Animations;
using EFT.InventoryLogic;
using UnityEngine;

namespace FOVFix.AutoOffset
{
    // Resolve the renderer used for measurement independently of the current
    // view. The game keeps control of which mode and glass are actually visible.
    internal sealed class ScopeLinks
    {
        ScopePrefabCache? lastActive, owner;
        int lastMode, lastOwnerMode, selected;
        bool lastOptic, secondary;

        // A standalone dot has no session. Avoid walking its attachment tree
        // every frame, but retry briefly if a parent is still being activated.
        int unpairedCount;
        float retryAt;
        Transform? lens, root;
        internal bool HasView => !ReferenceEquals(lastActive, null);

        internal bool Borrowed(Transform part, Transform? thermal, Transform? night)
        {
            // A clip-on borrows another item's night or thermal component.
            // Keep checking live membership, but resolve the housing only once.
            if (part != lens || !root || !part.IsChildOf(root))
            {
                lens = part;
                root = LensSource.Root(part);
            }
            return root != null && ((thermal != null && !thermal.IsChildOf(root)) ||
                (night != null && !night.IsChildOf(root)));
        }

        internal bool Find(ProceduralWeaponAnimation pwa, bool optic, out ScopePrefabCache source,
            out int mode, out bool linked)
        {
            source = null!; mode = -1; linked = false;
            var aims = pwa.ScopeAimTransforms;
            if (aims == null || aims.Count == 0 || pwa.AimIndex < 0) return false;
            var aim = pwa.CurrentScope;
            if (aim == null) return false;
            var active = aim.ScopePrefabCache;
            if (active == null || active.CurrentModeId < 0 || active.CurrentModeId >= active.ModesCount) return false;
            int index = active.CurrentModeId;
            if (lastActive == active && lastMode == index && lastOptic == optic)
            {
                if (owner != null && owner.CurrentModeId == lastOwnerMode)
                {
                    source = owner; mode = selected; linked = secondary;
                    return true;
                }
                if (owner == null && aims.Count == unpairedCount && ScopeOffset.Now < retryAt) return false;
            }
            Clear();

            var info = active.GetScopeModeInfo(index);
            if (info == null) return false;
            source = active;
            if (optic && info.OpticSight)
            {
                mode = PrimaryMode(active, aim.Mod, index);
                linked = mode != index;
            }
            else
            {
                // HHS-style hybrids keep the magnified lens in a disabled sibling mode.
                if (!info.CollimatorSight && !active.HasCollimators) return false;
                linked = true;
                mode = PrimaryMode(active, aim.Mod, index);
                if (mode < 0)
                {
                    Transform? dot = null;
                    // Only a parent optic or a second slot on its dedicated mount
                    // can own a separate 1x. Never pick a random installed optic.
                    int best = 0;
                    bool ambiguous = false;
                    foreach (var other in aims)
                    {
                        if (other == null) continue;
                        var candidate = other.ScopePrefabCache;
                        if (candidate == null || candidate == active || !candidate.HasOptics) continue;
                        dot ??= LensSource.Root(active.transform);
                        if (!dot) break;
                        int rank = LensSource.Relation(dot, LensSource.Root(candidate.transform));
                        if (rank == 0 || rank < best) continue;
                        int m = PrimaryMode(candidate, other.Mod, candidate.CurrentModeId);
                        if (m < 0) continue;
                        if (rank == best)
                        {
                            if (candidate != source) ambiguous = true;
                            continue;
                        }
                        source = candidate; mode = m; best = rank; ambiguous = false;
                    }
                    if (ambiguous || mode < 0)
                    {
                        lastActive = active; lastMode = index; lastOptic = optic;
                        unpairedCount = aims.Count;
                        retryAt = ScopeOffset.Now + .1f;
                        return false;
                    }
                }
            }
            if (mode < 0) return false;
            lastActive = active; lastMode = index; lastOptic = optic;
            owner = source; selected = mode; lastOwnerMode = source.CurrentModeId; secondary = linked;
            return true;
        }

        static int PrimaryMode(ScopePrefabCache cache, SightComponent mod, int index)
        {
            int count = cache.ModesCount;
            if (index < 0 || index >= count) return -1;
            bool activeLens = cache.GetScopeModeInfo(index)?.OpticSight;
            if (count == 1) return activeLens ? index : -1;

            // A 1x mode can itself be a PiP optic. Only use the zoom table
            // when its indices line up with the physical mode list.
            float[][]? table = mod?._template?.Zooms;
            int slot = mod != null ? mod.SelectedScope : -1;
            float[]? zooms = table != null && slot >= 0 && slot < table.Length ? table[slot] : null;
            if (zooms?.Length != count) zooms = null;
            if (activeLens && (zooms == null || zooms[index] <= 0 || zooms[index] > 1.01f)) return index;

            int choice = -1;
            for (int i = 0; i < count; i++)
            {
                if (i == index || !cache.GetScopeModeInfo(i)?.OpticSight) continue;
                if (zooms != null && zooms[i] > 1.01f) return i;
                if (!activeLens && choice < 0) choice = i;
            }
            return activeLens ? index : choice;
        }

        internal void Clear()
        {
            lastActive = owner = null;
            lens = root = null;
            retryAt = 0;
        }
    }
}
