using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;

namespace AutoExile.Systems
{
    /// <summary>
    /// Fault-tolerant wrappers around ExileCore's ActorSkill properties that internally read
    /// ActorSkill.Stats (which can throw ArgumentException: duplicate Key 0 during transient
    /// PoE memory updates on zone transition or skill bar refresh).
    /// </summary>
    public static class SafeSkillHelper
    {
        public static bool IsOnCooldown(ActorSkill? skill)
        {
            if (skill == null) return false;
            try
            {
                if (Cooldown(skill) <= 0.2f) return false;
                return skill.IsOnCooldown;
            }
            catch { return false; }
        }

        public static bool CanBeUsed(ActorSkill? skill, bool fallback = true)
        {
            if (skill == null) return fallback;
            try
            {
                // Delegate directly to ExileCore's ActorSkill.CanBeUsed — do NOT pre-check TotalUses/RemainingUses
                // because normal 0-cooldown attacks (e.g. ElementalHitAltX) can report RemainingUses == 0!
                return skill.CanBeUsed;
            }
            catch
            {
                try
                {
                    if (Cooldown(skill) > 0.2f && skill.IsOnCooldown) return false;
                }
                catch { }
                return fallback;
            }
        }

        public static bool IsInstant(ActorSkill? skill)
        {
            if (skill == null) return false;
            try { return skill.IsInstant; }
            catch { return false; }
        }

        public static float Cooldown(ActorSkill? skill)
        {
            if (skill == null) return 0f;
            try { return skill.Cooldown; }
            catch { return 0f; }
        }

        public static int Cost(ActorSkill? skill)
        {
            if (skill == null) return 0;
            try { return skill.Cost; }
            catch { return 0; }
        }

        public static Dictionary<GameStat, int>? TryGetStats(ActorSkill? skill)
        {
            if (skill == null) return null;
            try { return skill.Stats; }
            catch { return null; }
        }
    }
}
