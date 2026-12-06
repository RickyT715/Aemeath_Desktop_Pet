using System.Windows.Threading;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Engine;

/// <summary>
/// Runtime environment and companion context fed into <see cref="BehaviorEngine"/>
/// to drive context-aware ambient animation weights and Work/Pomodoro suppression.
/// </summary>
public sealed class BehaviorContext
{
    public double Affection { get; set; } = 50;
    public ActivityContext ActivityContext { get; set; } = ActivityContext.Default;
    public bool IsCodingActive { get; set; }
    public bool IsPomodoroWork { get; set; }
    public bool IsPomodoroBreak { get; set; }
    public bool IsNearWindowEdge { get; set; }
    public bool IsNearTaskbar { get; set; }
    public bool EnableWindowPerching { get; set; } = true;
    public bool EnableCodingCompanionReactions { get; set; } = true;
    public bool EnableWeatherReactions { get; set; }
    public string ActiveWeather { get; set; } = "";
    public bool ReduceMotion { get; set; }
    public bool EnableBlackCat { get; set; } = true;

    /// <summary>
    /// Optional deterministic time-period override (null uses live wall-clock time).
    /// </summary>
    public TimeAwareness.TimePeriod? TimePeriodOverride { get; set; }

    /// <summary>
    /// Optional afternoon flag override for deterministic tests.
    /// </summary>
    public bool? IsAfternoonOverride { get; set; }
}

/// <summary>
/// FSM with weighted-random behavior selection and 5-tier priority enforcement for Aemeath.
/// Drives state transitions and animation changes across all 41 PetStates.
/// </summary>
public class BehaviorEngine
{
    private static readonly Random _rng = new();

    private readonly DispatcherTimer _behaviorTimer;
    internal PetState _currentState = PetState.Idle;
    private PetState _previousState = PetState.Idle;
    internal DateTime _stateEnteredAt = DateTime.UtcNow;
    internal double _stateDuration; // seconds before auto-transition

    // Stats & environment context for conditional weights
    private double _mood = 60;
    private double _energy = 70;
    private BehaviorContext _context = new();

    public event Action<PetState, AnimationInfo>? StateChanged;

    public PetState CurrentState => _currentState;
    public PetState PreviousState => _previousState;
    public BehaviorContext Context => _context;

    /// <summary>
    /// When true, Sing and IdolDance weights are forced to 0 in idle transitions.
    /// Set by PetWindow based on pomodoro work mode or missing music folder.
    /// </summary>
    public bool SuppressSinging { get; set; }

    /// <summary>
    /// Maps every state (all 41 PetState values) to its canonical animation metadata and priority tier.
    /// </summary>
    private static readonly Dictionary<PetState, AnimationInfo> StateAnimations = new()
    {
        // Core states (Phase 1)
        [PetState.Idle] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.FlyRight] = new("normal_flying", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.FlyLeft] = new("normal_flying", Loop: true, Fps: 9.0, Mirror: true, Priority: StatePriority.ContextualAmbient),
        [PetState.Fall] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.DirectPhysicsInput),
        [PetState.Drag] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.DirectPhysicsInput),
        [PetState.Thrown] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.DirectPhysicsInput),
        [PetState.Landing] = new("happy_jumping", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.DirectPhysicsInput),
        [PetState.Wave] = new("happy_hand_waving", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
        [PetState.Laugh] = new("laugh", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.Sigh] = new("sign", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.PetHappy] = new("happy_jumping", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ReactiveEvent),

        // Personality states (Phase 4 + V8.2 placeholder upgrades)
        [PetState.Sing] = new("listening_music", Loop: true, Fps: 25.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.PlayGame] = new("play_game", Loop: true, Fps: 10.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.PaperPlane] = new("happy_hand_waving", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
        [PetState.Glitch] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.Sleep] = new("sleep_curl", Loop: true, Fps: 6.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.LookAtUser] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.Chat] = new("laugh", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ActiveSession),
        [PetState.CatLap] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.PetCat] = new("happy_jumping", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ReactiveEvent),

        // Window edge states (Phase 2b + V8.2 upgrades)
        [PetState.PeekEdge] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.LieOnWindow] = new("lie_on_window", Loop: true, Fps: 8.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.HideTaskbar] = new("peek_bottom", Loop: true, Fps: 8.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.ClingEdge] = new("normal", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),

        // Voice & screen states (Phase 5b/5c)
        [PetState.Speaking] = new("laugh", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ActiveSession),
        [PetState.ScreenComment] = new("laugh", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ActiveSession),

        // Expanded V8.2 companion & activity states
        [PetState.StretchYawn] = new("stretch_yawn", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.ReadBook] = new("read_book", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.TypeOnLaptop] = new("type_laptop", Loop: true, Fps: 12.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.SipDrink] = new("sip_drink", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.IdolDance] = new("idol_dance", Loop: true, Fps: 12.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.HologramHack] = new("hologram_hack", Loop: true, Fps: 12.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
        [PetState.WaveGoodbye] = new("wave_goodbye", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.CriticalLifecycle),
        [PetState.Celebrate] = new("celebrate", Loop: false, Fps: 10.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
        [PetState.PomodoroFocus] = new("pomodoro_focus", Loop: true, Fps: 8.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.PomodoroBreak] = new("pomodoro_break", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.WeatherReact] = new("weather_react", Loop: true, Fps: 9.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.ShyBlush] = new("shy_blush", Loop: false, Fps: 9.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
        [PetState.SleepyNod] = new("sleepy_nod", Loop: true, Fps: 8.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.SitWindowBar] = new("sit_window_bar", Loop: true, Fps: 8.0, Mirror: false, Priority: StatePriority.ContextualAmbient),
        [PetState.ReactNotification] = new("react_notification", Loop: false, Fps: 10.0, Mirror: false, Priority: StatePriority.ReactiveEvent),
    };

    /// <summary>
    /// Base ambient idle transition table. Weights are dynamically adjusted by stats and <see cref="BehaviorContext"/>.
    /// </summary>
    private readonly List<(PetState state, int baseWeight, double minDuration, double maxDuration)> _idleTransitions = new()
    {
        (PetState.FlyRight,      15,  3.0,   8.0),
        (PetState.FlyLeft,       15,  3.0,   8.0),
        (PetState.Sing,           5,  5.0,  15.0),
        (PetState.Laugh,          5,  2.0,   4.0),
        (PetState.Sigh,           3,  3.0,   6.0),
        (PetState.PlayGame,       4,  8.0,  16.0),
        (PetState.PaperPlane,     3,  1.5,   2.0),
        (PetState.LookAtUser,     2,  3.0,   6.0),
        (PetState.PetCat,         2,  1.5,   2.0),
        (PetState.Sleep,          1, 30.0, 120.0),
        (PetState.Idle,          10,  4.0,  10.0),
        (PetState.StretchYawn,    4,  1.4,   1.4),
        (PetState.ReadBook,       4,  8.0,  16.0),
        (PetState.TypeOnLaptop,   0, 10.0,  22.0),
        (PetState.SipDrink,       3,  6.0,  12.0),
        (PetState.IdolDance,      3,  6.0,  14.0),
        (PetState.HologramHack,   2,  3.0,   8.0),
        (PetState.PomodoroFocus,  0, 15.0,  30.0),
        (PetState.PomodoroBreak,  0, 10.0,  20.0),
        (PetState.WeatherReact,   0,  7.0,  14.0),
        (PetState.SleepyNod,      0,  6.0,  12.0),
        (PetState.SitWindowBar,   0, 12.0,  30.0),
        (PetState.LieOnWindow,    0, 12.0,  25.0),
        (PetState.HideTaskbar,    0,  8.0,  18.0),
    };

    /// <summary>
    /// States that must never auto-transition on the ambient timer (user-driven, active session, or lifecycle).
    /// Note: Sleep is handled explicitly so it stays asleep until rested (Energy >= 80) or morning.
    /// </summary>
    private static readonly HashSet<PetState> NoAutoTransition = new()
    {
        PetState.Drag,
        PetState.Thrown,
        PetState.Fall,
        PetState.Chat,
        PetState.Speaking,
        PetState.ScreenComment,
        PetState.WaveGoodbye,
    };

    public BehaviorEngine()
    {
        _behaviorTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _behaviorTimer.Tick += OnBehaviorTick;
    }

    public void Start()
    {
        _stateDuration = RandomRange(3.0, 6.0);
        _stateEnteredAt = DateTime.UtcNow;
        TransitionTo(PetState.Idle);
        _behaviorTimer.Start();
    }

    public void Stop()
    {
        _behaviorTimer.Stop();
    }

    /// <summary>
    /// Update stats context for dynamic weight adjustment.
    /// </summary>
    public void SetStatsContext(double mood, double energy)
    {
        _mood = mood;
        _energy = energy;
    }

    /// <summary>
    /// Update stats context including affection for dynamic weight adjustment.
    /// </summary>
    public void SetStatsContext(double mood, double energy, double affection)
    {
        _mood = mood;
        _energy = energy;
        _context.Affection = affection;
    }

    /// <summary>
    /// Sets the active environment context (Pomodoro, coding IDE, window edges, weather, motion preferences).
    /// </summary>
    public void SetEnvironmentContext(BehaviorContext context)
    {
        _context = context ?? new BehaviorContext();
    }

    /// <summary>
    /// Force a state transition respecting <see cref="StatePriority"/> tiers unless <paramref name="forceOverride"/> is true.
    /// </summary>
    public bool ForceState(PetState newState, double? duration = null, bool forceOverride = false)
    {
        if (!forceOverride && GetPriority(newState) < GetPriority(_currentState))
            return false;

        return TransitionTo(newState, duration);
    }

    /// <summary>
    /// Returns to the previous state (used after one-shot reactions like Wave).
    /// Never overrides CriticalLifecycle (<see cref="PetState.WaveGoodbye"/>).
    /// </summary>
    public void ReturnToPrevious()
    {
        if (_currentState == PetState.WaveGoodbye)
            return;

        TransitionTo(_previousState);
    }

    /// <summary>
    /// Gets the canonical priority tier for a given state.
    /// </summary>
    public static StatePriority GetPriority(PetState state)
    {
        return GetAnimation(state).Priority;
    }

    /// <summary>
    /// Gets the canonical animation info for a given state. Returns idle animation as fallback.
    /// </summary>
    public static AnimationInfo GetAnimation(PetState state)
    {
        return StateAnimations.GetValueOrDefault(state, StateAnimations[PetState.Idle]);
    }

    /// <summary>
    /// Gets the animation info adjusted for live mood (uses <c>laugh_flying</c> alternate
    /// when flying at high mood &gt; 80).
    /// </summary>
    public static AnimationInfo GetAnimation(PetState state, double mood)
    {
        var anim = GetAnimation(state);
        if (mood > 80 && state is PetState.FlyRight or PetState.FlyLeft)
            return anim with { GifFileName = "laugh_flying" };
        return anim;
    }

    private void OnBehaviorTick(object? sender, EventArgs e)
    {
        SimulateBehaviorTick();
    }

    /// <summary>
    /// Runs one behavior tick. Exposed for testing.
    /// </summary>
    internal void SimulateBehaviorTick()
    {
        var elapsed = (DateTime.UtcNow - _stateEnteredAt).TotalSeconds;

        // Don't auto-transition during user-driven, active-session, or critical lifecycle states
        if (NoAutoTransition.Contains(_currentState))
            return;

        // Check if current state has expired
        if (elapsed < _stateDuration)
            return;

        // Sleep stays asleep until rested (Energy >= 80) or morning, then wakes via StretchYawn
        if (_currentState == PetState.Sleep)
        {
            if (_energy >= 80 || GetEffectiveTimePeriod() == TimeAwareness.TimePeriod.Morning)
                TransitionTo(PetState.StretchYawn, 1.4);
            return;
        }

        // SleepyNod chains naturally into Sleep (50% when sleep conditions met) or StretchYawn
        if (_currentState == PetState.SleepyNod)
        {
            if (ShouldSleepForContext() && _rng.NextDouble() < 0.5)
                TransitionTo(PetState.Sleep, RandomRange(30.0, 120.0));
            else
                TransitionTo(PetState.StretchYawn, 1.4);
            return;
        }

        // IdolDance bows out via a brief Wave when motion is allowed
        if (_currentState == PetState.IdolDance && !_context.IsPomodoroWork && !_context.ReduceMotion)
        {
            TransitionTo(PetState.Wave, 1.0);
            return;
        }

        // Timed reactive or one-shot states return calmly to PomodoroFocus or Idle
        if (GetPriority(_currentState) == StatePriority.ReactiveEvent
            || _currentState is PetState.Landing or PetState.StretchYawn)
        {
            TransitionTo(_context.IsPomodoroWork ? PetState.PomodoroFocus : PetState.Idle);
            return;
        }

        // Pick a new random ambient state based on dynamic weights
        PickNextIdleState();
    }

    private void PickNextIdleState()
    {
        var period = GetEffectiveTimePeriod();
        bool shouldSleep = ShouldSleepForContext();
        bool isAfternoon = _context.IsAfternoonOverride ?? (DateTime.Now.Hour >= 14 && DateTime.Now.Hour < 18);

        // Build adjusted weights based on stats & environment context
        var adjustedTransitions = new List<(PetState state, int weight, double minDur, double maxDur)>();

        foreach (var (state, baseWeight, minDur, maxDur) in _idleTransitions)
        {
            int weight = baseWeight;

            switch (state)
            {
                case PetState.FlyRight:
                case PetState.FlyLeft:
                    if (_context.ReduceMotion)
                        weight = 2;
                    else if (_context.IsPomodoroWork)
                        weight = 3;
                    break;

                case PetState.Sleep:
                    if (!shouldSleep)
                        weight = 0;
                    else
                        weight = _energy < 30 ? 5 : 2;
                    break;

                case PetState.SleepyNod:
                    if (period == TimeAwareness.TimePeriod.LateNight)
                        weight = 14;
                    else if (period == TimeAwareness.TimePeriod.Night || _energy < 35)
                        weight = 10;
                    else
                        weight = 0;
                    break;

                case PetState.Sigh:
                    if (_mood < 50)
                        weight = baseWeight * 2;
                    if (_mood > 70)
                        weight = 1;
                    break;

                case PetState.Laugh:
                    if (_mood > 70)
                        weight = (int)(baseWeight * 1.5);
                    if (_mood < 30)
                        weight = 1;
                    break;

                case PetState.PlayGame:
                    if (_energy < 20 || _context.IsPomodoroWork || _context.ReduceMotion)
                        weight = 0;
                    else if (_context.ActivityContext == ActivityContext.Gaming)
                        weight = 14;
                    break;

                case PetState.Sing:
                    if (_energy < 15 || _mood < 20 || SuppressSinging || _context.IsPomodoroWork || _context.ReduceMotion)
                        weight = 0;
                    break;

                case PetState.IdolDance:
                    if (_mood < 70 || _energy < 50 || SuppressSinging || _context.IsPomodoroWork || _context.ReduceMotion)
                        weight = 0;
                    else if (_mood >= 85)
                        weight = 7;
                    break;

                case PetState.PaperPlane:
                    if (_context.IsPomodoroWork || _context.ReduceMotion)
                        weight = 0;
                    break;

                case PetState.PetCat:
                    if (!_context.EnableBlackCat)
                        weight = 0;
                    break;

                case PetState.StretchYawn:
                    if (period == TimeAwareness.TimePeriod.Morning || _energy < 45)
                        weight = 8;
                    if (_context.IsPomodoroWork)
                        weight = Math.Max(1, weight / 2);
                    break;

                case PetState.ReadBook:
                    if (_energy < 20)
                        weight = 0;
                    else if (_context.ActivityContext == ActivityContext.StudyingCoding
                        || _context.IsCodingActive
                        || _context.IsPomodoroWork)
                        weight = 9;
                    break;

                case PetState.TypeOnLaptop:
                    if (_context.EnableCodingCompanionReactions
                        && (_context.IsCodingActive || _context.ActivityContext == ActivityContext.StudyingCoding))
                        weight = 18;
                    else if (_context.IsPomodoroWork)
                        weight = 10;
                    else
                        weight = 0;
                    break;

                case PetState.SipDrink:
                    if (_context.IsPomodoroBreak || period == TimeAwareness.TimePeriod.Evening || isAfternoon)
                        weight = 8;
                    else if (_previousState == PetState.TypeOnLaptop)
                        weight = 7;
                    break;

                case PetState.HologramHack:
                    if (_energy < 35)
                        weight = 0;
                    break;

                case PetState.PomodoroFocus:
                    weight = _context.IsPomodoroWork ? 25 : 0;
                    break;

                case PetState.PomodoroBreak:
                    weight = _context.IsPomodoroBreak ? 20 : 0;
                    break;

                case PetState.WeatherReact:
                    weight = _context.EnableWeatherReactions && !string.IsNullOrWhiteSpace(_context.ActiveWeather) ? 6 : 0;
                    break;

                case PetState.SitWindowBar:
                case PetState.LieOnWindow:
                    weight = _context.IsNearWindowEdge && _context.EnableWindowPerching && !_context.ReduceMotion ? 7 : 0;
                    break;

                case PetState.HideTaskbar:
                    weight = _context.IsNearTaskbar && !_context.ReduceMotion ? 8 : 0;
                    break;
            }

            if (weight > 0)
                adjustedTransitions.Add((state, weight, minDur, maxDur));
        }

        // Weighted random selection
        int totalWeight = 0;
        foreach (var (_, weight, _, _) in adjustedTransitions)
            totalWeight += weight;

        if (totalWeight == 0)
        {
            TransitionTo(PetState.Idle);
            return;
        }

        int roll = _rng.Next(totalWeight);
        int cumulative = 0;

        foreach (var (state, weight, minDur, maxDur) in adjustedTransitions)
        {
            cumulative += weight;
            if (roll < cumulative)
            {
                TransitionTo(state, RandomRange(minDur, maxDur));
                return;
            }
        }

        TransitionTo(PetState.Idle);
    }

    private TimeAwareness.TimePeriod GetEffectiveTimePeriod()
    {
        return _context.TimePeriodOverride ?? TimeAwareness.GetCurrentPeriod();
    }

    private bool ShouldSleepForContext()
    {
        var period = GetEffectiveTimePeriod();
        return period is TimeAwareness.TimePeriod.LateNight
            || (period is TimeAwareness.TimePeriod.Night && _energy < 30);
    }

    private bool TransitionTo(PetState newState, double? duration = null)
    {
        if (newState == _currentState && _currentState != PetState.Idle)
            return false;

        _previousState = _currentState;
        _currentState = newState;
        _stateEnteredAt = DateTime.UtcNow;
        _stateDuration = duration ?? RandomRange(4.0, 10.0);

        var anim = GetAnimation(newState, _mood);
        StateChanged?.Invoke(newState, anim);
        return true;
    }

    private static double RandomRange(double min, double max)
    {
        return min + _rng.NextDouble() * (max - min);
    }
}
