using System.Collections.Generic;

namespace AutoExile.Modes.WaveFarm.Tasks
{
    /// <summary>
    /// Deterministic priority-ordered task pipeline for WaveFarm.
    /// Executes tasks from highest priority (P0 Survival) to lowest (P6 Explore/Boss)
    /// and stops on the first task that claims the tick.
    /// </summary>
    public sealed class WaveTaskPipeline
    {
        private readonly List<IWaveTask> _tasks = new();
        private bool _sorted;

        public string LastHandledTask { get; private set; } = "";

        public void Register(IWaveTask task)
        {
            _tasks.Add(task);
            _sorted = false;
        }

        public WaveTaskResult Run(WaveTickFrame frame)
        {
            if (!_sorted)
            {
                _tasks.Sort((a, b) => ((int)a.Priority).CompareTo((int)b.Priority));
                _sorted = true;
            }

            for (int i = 0; i < _tasks.Count; i++)
            {
                var task = _tasks[i];
                var res = task.Tick(frame);
                if (res != WaveTaskResult.Continue)
                {
                    LastHandledTask = task.Name;
                    return res;
                }
            }

            LastHandledTask = "None";
            return WaveTaskResult.Continue;
        }
    }
}
