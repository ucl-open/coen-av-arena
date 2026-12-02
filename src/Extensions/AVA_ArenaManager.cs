// AVA_ArenaManager.cs
// Top-level workflow state manager for the arena.
//
// Tracks three states:
//   Config     → preflight checks (Arduino ready, CSV loaded, etc.)
//   Idle       → all systems ready, waiting for experimenter to start
//   Experiment → experiment is running, trial states managed by AVA_TrialManager
//
// Handles global reset on workflow startup so static fields don't carry
// over from a previous run within the same Bonsai session.
//
// @hamid

using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bonsai;

public enum AVA_ArenaState
{
    Config,      // Preflight: awaiting hardware/software ready signals
    Idle,        // All systems ready, waiting for session start (e.g. Tab press)
    Experiment   // Experiment is running (trial states managed by AVA_TrialManager)
}

public static class AVA_ArenaManager
{
    private static AVA_ArenaState _state;

    private static BehaviorSubject<AVA_ArenaState> _stateSubject =
        new BehaviorSubject<AVA_ArenaState>(AVA_ArenaState.Config);

    // Observable stream of state changes
    public static IObservable<AVA_ArenaState> StateChanged
    {
        get { return _stateSubject; }
    }

    public static AVA_ArenaState State
    {
        get { return _state; }
        set
        {
            AVA_ArenaState previous = _state;
            _state = value;
            _stateSubject.OnNext(value);
            Console.WriteLine(
                String.Format("ArenaState: {0} -> {1}", previous, _state));
        }
    }

    // Resets the arena, experiment, and trial managers.
    // Called once on workflow startup by AVA_ArenaReset.
    public static void Reset()
    {
        // Banner
        Console.WriteLine("");
        Console.WriteLine("");
        Console.WriteLine("");
        Console.WriteLine("");
        Console.WriteLine("");
        Console.WriteLine("  ------------------------------------");
        Console.WriteLine("     ___  _    __   ___                          ");
        Console.WriteLine("    /   || |  / /  /   |  ________  ____  ____ _ ");
        Console.WriteLine("   / /| || | / /  / /| | / ___/ _ \\/ __ \\/ __ `/");
        Console.WriteLine("  / ___ || |/ /  / ___ |/ /  /  __/ / / / /_/ / ");
        Console.WriteLine(" /_/  |_||___/  /_/  |_/_/   \\___/_/ /_/\\__,_/  ");
        Console.WriteLine("");
        Console.WriteLine("  ------------------------------------");
        Console.WriteLine("");

        _state = AVA_ArenaState.Config;
        _stateSubject.OnNext(AVA_ArenaState.Config);
        Console.WriteLine("ArenaState: Config");

        // Also reset the experiment and trial managers
        AVA_ExperimentManager.Reset();
        AVA_TrialManager.Reset();

    }
}

// Reset node: resets the entire arena (state + trial manager) on workflow start.
// Drop this at the top level of your workflow. It emits the arena state stream
// so you can observe it, but no connections are required.
//
// Wiring:
//   AVA_ArenaReset  (standalone, no connections needed)

[Description("Resets the arena and trial manager on workflow start. Place at the top level of the workflow.")]
public class AVA_ArenaReset : Source<AVA_ArenaState>
{
    public override IObservable<AVA_ArenaState> Generate()
    {
        return Observable.Defer(() =>
        {
            AVA_ArenaManager.Reset();
            return AVA_ArenaManager.StateChanged;
        });
    }
}


// Source node that emits the current arena state whenever it changes.
//
// Example — gate on Experiment state:
//   AVA_ArenaStateSource → Condition (it == Experiment) → ...

[Description("Emits the current arena state whenever it changes.")]
public class AVA_ArenaStateSource : Source<AVA_ArenaState>
{
    public override IObservable<AVA_ArenaState> Generate()
    {
        return AVA_ArenaManager.StateChanged;
    }
}


// Transition node: sets AVA_ArenaManager.State to a configurable target state.
// Accepts any input type and passes it through.
//
// Examples:
//   Preflight CombineLatest → AVA_ArenaStateTransition (TargetState: Idle)
//   KeyDown(Tab) → AVA_ArenaStateTransition (TargetState: Experiment)

[Description("Transitions the arena state. Accepts any input type and passes it through.")]
public class AVA_ArenaStateTransition : Combinator
{
    [Description("The state to transition to.")]
    public AVA_ArenaState TargetState { get; set; }

    public AVA_ArenaStateTransition()
    {
        TargetState = AVA_ArenaState.Config;
    }

    public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(input =>
        {
            AVA_ArenaManager.State = TargetState;
            return input;
        });
    }
}
