namespace AutoExile.Modes
{
    /// <summary>
    /// Dedicated top-level bot mode for PoE 3.30 Automatic Atlas Progression.
    /// Reuses WaveFarmMode's full hideout/combat/loot/mechanic engine with Atlas Progression
    /// automatically enabled, while still supporting FallbackToRegularFarm when finished.
    /// </summary>
    public sealed class AtlasProgressionMode : WaveFarm.WaveFarmMode
    {
        public override string Name => "Atlas Progression";
        protected override bool ForceAtlasProgression => true;
    }
}
