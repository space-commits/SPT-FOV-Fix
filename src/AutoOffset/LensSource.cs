using System;
using UnityEngine;

namespace FOVFix.AutoOffset
{
    internal static class LensSource
    {
        internal static Transform? Root(Transform part)
        {
            while (part && part.parent)
            {
                if (part.parent.name.StartsWith("mod_", StringComparison.OrdinalIgnoreCase)) return part;
                part = part.parent;
            }
            return null;
        }

        internal static int Relation(Transform? dot, Transform? optic)
        {
            if (dot == null || optic == null || dot == optic) return 0;
            if (dot.IsChildOf(optic)) return 2;
            // A dot adapter may sit in a sibling slot of a scope ring mount.
            var mount = optic.parent ? optic.parent.parent : null;
            if (mount == null || !mount.name.StartsWith("mount_", StringComparison.OrdinalIgnoreCase) ||
                !optic.parent.name.StartsWith("mod_scope", StringComparison.OrdinalIgnoreCase)) return 0;
            for (var slot = dot.parent; slot && slot != mount; slot = slot.parent)
                if (slot.parent == mount && slot != optic.parent &&
                    slot.name.StartsWith("mod_scope", StringComparison.OrdinalIgnoreCase)) return 1;
            return 0;
        }
    }
}
