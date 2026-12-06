using System.Windows.Threading;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Manages Aemeath's stats: loading, saving, offline decay, interaction effects, periodic energy drain.
/// </summary>
public class StatsService
{
    private readonly JsonPersistenceService _persistence;
    private readonly DispatcherTimer _decayTimer;

    public AemeathStats Stats { get; private set; } = new();

    /// <summary>
    /// Optional provider returning Aemeath's current FSM state so Sleep regenerates Energy
    /// and PomodoroFocus halts idle mood drift.
    /// </summary>
    public Func<PetState>? CurrentStateProvider { get; set; }

    public event Action? StatsChanged;

    public StatsService(JsonPersistenceService persistence)
    {
        _persistence = persistence;

        _decayTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _decayTimer.Tick += OnDecayTick;
    }

    /// <summary>
    /// Loads stats from disk and applies offline decay.
    /// </summary>
    public void Load()
    {
        Stats = _persistence.LoadStats() ?? new AemeathStats();
        Stats.ApplyOfflineDecay(Stats.LastSeen);
        Stats.Clamp();
        StatsChanged?.Invoke();
    }

    public void Save()
    {
        Stats.LastSeen = DateTime.UtcNow;
        _persistence.SaveStats(Stats);
    }

    public void Start()
    {
        _decayTimer.Start();
    }

    public void Stop()
    {
        _decayTimer.Stop();
        Save();
    }

    // --- Interaction effects ---

    public void OnChatted()
    {
        Stats.Adjust(StatType.Mood, 3);
        Stats.Adjust(StatType.Affection, 2);
        Stats.TotalChats++;
        StatsChanged?.Invoke();
    }

    public void OnPetted()
    {
        Stats.Adjust(StatType.Mood, 5);
        Stats.Adjust(StatType.Affection, 3);
        Stats.TotalPets++;
        StatsChanged?.Invoke();
    }

    public void OnSang()
    {
        Stats.Adjust(StatType.Mood, 8);
        Stats.Adjust(StatType.Energy, -5);
        Stats.TotalSongs++;
        StatsChanged?.Invoke();
    }

    public void OnPaperPlaneThrown()
    {
        Stats.Adjust(StatType.Mood, 2);
        Stats.Adjust(StatType.Energy, -2);
        Stats.TotalPaperPlanes++;
        StatsChanged?.Invoke();
    }

    public void OnGamePlayed()
    {
        Stats.Adjust(StatType.Mood, 6);
        Stats.Adjust(StatType.Energy, -8);
        Stats.TotalGames++;
        StatsChanged?.Invoke();
    }

    public void OnShyBlush()
    {
        Stats.Adjust(StatType.Mood, 4);
        Stats.Adjust(StatType.Affection, 5);
        StatsChanged?.Invoke();
    }

    public void OnCelebrated()
    {
        Stats.Adjust(StatType.Mood, 5);
        Stats.Adjust(StatType.Affection, 2);
        StatsChanged?.Invoke();
    }

    public void OnSippedDrink()
    {
        Stats.Adjust(StatType.Energy, 4);
        Stats.Adjust(StatType.Mood, 2);
        StatsChanged?.Invoke();
    }

    public void OnIdolDanced()
    {
        Stats.Adjust(StatType.Mood, 6);
        Stats.Adjust(StatType.Energy, -5);
        Stats.Adjust(StatType.Affection, 1);
        StatsChanged?.Invoke();
    }

    public void OnPomodoroBreak()
    {
        Stats.Adjust(StatType.Energy, 6);
        Stats.Adjust(StatType.Mood, 4);
        StatsChanged?.Invoke();
    }

    public void OnStretchYawn()
    {
        Stats.Adjust(StatType.Energy, 2);
        Stats.Adjust(StatType.Mood, 1);
        StatsChanged?.Invoke();
    }

    public void OnWaveGoodbye()
    {
        Stats.Adjust(StatType.Affection, 1);
        StatsChanged?.Invoke();
    }

    // --- Periodic energy decay / sleep regeneration ---

    private void OnDecayTick(object? sender, EventArgs e)
    {
        SimulateDecayTick();
    }

    internal void SimulateDecayTick()
    {
        var currentState = CurrentStateProvider?.Invoke();

        if (currentState == PetState.Sleep)
        {
            // Regenerate +2 Energy while sleeping
            Stats.Adjust(StatType.Energy, 2);
        }
        else
        {
            // -1 energy every 5 minutes of active use
            Stats.Adjust(StatType.Energy, -1);
        }

        // Slight mood drift toward 50 (paused during steady PomodoroFocus)
        if (currentState != PetState.PomodoroFocus)
        {
            if (Stats.Mood > 55)
                Stats.Adjust(StatType.Mood, -0.5);
            else if (Stats.Mood < 45)
                Stats.Adjust(StatType.Mood, 0.5);
        }

        StatsChanged?.Invoke();
    }
}
