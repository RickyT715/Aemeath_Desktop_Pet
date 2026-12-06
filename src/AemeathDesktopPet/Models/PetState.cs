namespace AemeathDesktopPet.Models;

/// <summary>
/// All possible states for Aemeath's behavior FSM.
/// </summary>
public enum PetState
{
    // Core states (Phase 1)
    Idle,
    FlyLeft,
    FlyRight,
    Fall,
    Drag,
    Thrown,
    Landing,
    Wave,
    Laugh,
    Sigh,
    PetHappy,

    // Personality states (Phase 4)
    Sing,
    PlayGame,
    PaperPlane,
    Glitch,
    Sleep,
    LookAtUser,
    Chat,
    CatLap,
    PetCat,

    // Window edge states (Phase 2b)
    PeekEdge,
    LieOnWindow,
    HideTaskbar,
    ClingEdge,

    // Voice & screen states (Phase 5b/5c)
    Speaking,
    ScreenComment,

    // Expanded companion & activity states (V8.2)
    StretchYawn,
    ReadBook,
    TypeOnLaptop,
    SipDrink,
    IdolDance,
    HologramHack,
    WaveGoodbye,
    Celebrate,
    PomodoroFocus,
    PomodoroBreak,
    WeatherReact,
    ShyBlush,
    SleepyNod,
    SitWindowBar,
    ReactNotification,
}

/// <summary>
/// Five-tier priority hierarchy preventing ambient states from clobbering
/// active sessions, direct physics input, or critical lifecycle animations.
/// </summary>
public enum StatePriority
{
    ContextualAmbient = 0,
    ReactiveEvent = 1,
    ActiveSession = 2,
    DirectPhysicsInput = 3,
    CriticalLifecycle = 4,
}

/// <summary>
/// Metadata for an animation: which GIF file, loop mode, FPS, mirror flag, and priority tier.
/// </summary>
public record AnimationInfo(
    string GifFileName,
    bool Loop,
    double Fps = 9.0,
    bool Mirror = false,
    StatePriority Priority = StatePriority.ContextualAmbient);
