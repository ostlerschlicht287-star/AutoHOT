using System.Numerics;
using AutoExile.Modes.Shared;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Strict deterministic priority tiers inspired by DreamPoeBot / MapBotEx TaskManager.
    /// Higher-priority survival and combat tasks ALWAYS preempt mechanics and exploration.
    /// </summary>
    public enum WaveTaskPriority
    {
        Survival = 0,
        ModalMechanic = 10,
        ActiveMechanic = 20,
        Combat = 30,
        WorldActivation = 40,
        LootPickup = 50,
        ExploreAndBoss = 60,
    }

    public enum WaveTaskResult
    {
        /// <summary>Task did not claim this tick — continue down the priority pipeline.</summary>
        Continue,
        /// <summary>Task handled this tick — stay in map (WaveTick.Tick returns false).</summary>
        Handled,
        /// <summary>Task signaled map completion / exit (WaveTick.Tick returns true).</summary>
        ExitMap,
    }

    /// <summary>
    /// Per-tick immutable frame context passed down the WaveTaskPipeline.
    /// </summary>
    public sealed class WaveTickFrame
    {
        public BotContext Ctx { get; init; } = null!;
        public Vector2 PlayerPos { get; init; }
        public bool IsRanged { get; init; }
        public bool AtlasBossRush { get; init; }
        public WaveConfig Config { get; init; } = null!;
        public WorldThreatSnapshot Safety { get; init; }
    }

    /// <summary>
    /// Single-responsibility priority task in the WaveFarm tick pipeline.
    /// </summary>
    public interface IWaveTask
    {
        WaveTaskPriority Priority { get; }
        string Name { get; }
        WaveTaskResult Tick(WaveTickFrame frame);
    }

    /// <summary>
    /// Lightweight delegate-backed task adapter for clean composition inside WaveTick.
    /// </summary>
    public sealed class DelegateWaveTask : IWaveTask
    {
        private readonly Func<WaveTickFrame, WaveTaskResult> _handler;

        public WaveTaskPriority Priority { get; }
        public string Name { get; }

        public DelegateWaveTask(WaveTaskPriority priority, string name, Func<WaveTickFrame, WaveTaskResult> handler)
        {
            Priority = priority;
            Name = name;
            _handler = handler;
        }

        public WaveTaskResult Tick(WaveTickFrame frame) => _handler(frame);
    }
}
