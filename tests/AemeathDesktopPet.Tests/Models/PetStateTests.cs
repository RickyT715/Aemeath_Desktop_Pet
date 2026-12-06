using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Tests.Models;

public class PetStateTests
{
    [Fact]
    public void PetState_HasAllCoreStates()
    {
        // Phase 1 core states
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Idle));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.FlyLeft));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.FlyRight));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Fall));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Drag));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Thrown));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Landing));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Wave));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Laugh));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Sigh));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.PetHappy));
    }

    [Fact]
    public void PetState_HasPersonalityStates()
    {
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Sing));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Sleep));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Chat));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Glitch));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.LookAtUser));
    }

    [Fact]
    public void PetState_HasWindowEdgeStates()
    {
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.PeekEdge));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.LieOnWindow));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.HideTaskbar));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.ClingEdge));
    }

    [Fact]
    public void PetState_HasVoiceAndScreenStates()
    {
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.Speaking));
        Assert.True(Enum.IsDefined(typeof(PetState), PetState.ScreenComment));
    }

    [Fact]
    public void PetState_HasExpandedV82States_InExactSpecOrder()
    {
        var expectedNewStates = new[]
        {
            (PetState.StretchYawn, 26),
            (PetState.ReadBook, 27),
            (PetState.TypeOnLaptop, 28),
            (PetState.SipDrink, 29),
            (PetState.IdolDance, 30),
            (PetState.HologramHack, 31),
            (PetState.WaveGoodbye, 32),
            (PetState.Celebrate, 33),
            (PetState.PomodoroFocus, 34),
            (PetState.PomodoroBreak, 35),
            (PetState.WeatherReact, 36),
            (PetState.ShyBlush, 37),
            (PetState.SleepyNod, 38),
            (PetState.SitWindowBar, 39),
            (PetState.ReactNotification, 40),
        };

        Assert.Equal(0, (int)PetState.Idle);
        Assert.Equal(25, (int)PetState.ScreenComment);

        foreach (var (state, ordinal) in expectedNewStates)
        {
            Assert.True(Enum.IsDefined(typeof(PetState), state));
            Assert.Equal(ordinal, (int)state);
        }
    }

    [Fact]
    public void StatePriority_HasFiveOrderedTiers()
    {
        Assert.Equal(0, (int)StatePriority.ContextualAmbient);
        Assert.Equal(1, (int)StatePriority.ReactiveEvent);
        Assert.Equal(2, (int)StatePriority.ActiveSession);
        Assert.Equal(3, (int)StatePriority.DirectPhysicsInput);
        Assert.Equal(4, (int)StatePriority.CriticalLifecycle);
        Assert.Equal(5, Enum.GetValues<StatePriority>().Length);
    }

    [Fact]
    public void PetState_TotalCount()
    {
        var values = Enum.GetValues<PetState>();
        Assert.Equal(41, values.Length);
    }
}
