// AVA_StateManager.cs
// Top-level workflow state manager for the arena.
//
// Tracks three states:
//   Config     → preflight checks (Arduino ready, CSV loaded, etc.)
//   Idle       → all systems ready, waiting for experimenter to start
//   Experiment → experiment is running, trial phases managed by AVA_TrialManager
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

public enum AVA_State
{
    Config,      // Preflight: awaiting hardware/software ready signals
    Idle,        // All systems ready, waiting for session start (e.g. Tab press)
    Experiment   // Experiment is running (trial phases managed by AVA_TrialManager)
}

public static class AVA_StateManager
{
    private static AVA_State _state;

    private static BehaviorSubject<AVA_State> _stateSubject =
        new BehaviorSubject<AVA_State>(AVA_State.Config);

    // Observable stream of state changes
    public static IObservable<AVA_State> StateChanged
    {
        get { return _stateSubject; }
    }

    public static AVA_State State
    {
        get { return _state; }
        set
        {
            AVA_State previous = _state;
            _state = value;
            _stateSubject.OnNext(value);
            Console.WriteLine(
                String.Format("ArenaState: {0} -> {1}", previous, _state));
        }
    }

    // Resets both the arena state and the trial manager.
    // Called once on workflow startup by AVA_ArenaReset.
    public static void Reset()
    {
        _state = AVA_State.Config;
        _stateSubject.OnNext(AVA_State.Config);

        // Also reset the trial manager
        AVA_TrialManager.Reset();

        Console.WriteLine("Arena: Reset to Config");
    }
}


// Reset node: resets the entire arena (state + trial manager) on workflow start.
// Drop this at the top level of your workflow. It emits the arena state stream
// so you can observe it, but no connections are required.
//
// Wiring:
//   AVA_ArenaReset  (standalone, no connections needed)

[Description("Resets the arena and trial manager on workflow start. Place at the top level of the workflow.")]
public class AVA_ArenaReset : Source<AVA_State>
{
    public override IObservable<AVA_State> Generate()
    {
        return Observable.Defer(() =>
        {
            AVA_StateManager.Reset();
            return AVA_StateManager.StateChanged;
        });
    }
}


// Source node that emits the current arena state whenever it changes.
//
// Example — gate on Experiment state:
//   AVA_StateSource → Condition (it == Experiment) → ...

[Description("Emits the current arena state whenever it changes.")]
public class AVA_StateSource : Source<AVA_State>
{
    public override IObservable<AVA_State> Generate()
    {
        return AVA_StateManager.StateChanged;
    }
}


// Transition node: sets AVA_StateManager.State to a configurable target state.
// Accepts any input type and passes it through.
//
// Examples:
//   Preflight CombineLatest → AVA_StateTransition (TargetState: Idle)
//   KeyDown(Tab) → AVA_StateTransition (TargetState: Experiment)

[Description("Transitions the arena state. Accepts any input type and passes it through.")]
public class AVA_StateTransition : Combinator
{
    [Description("The state to transition to.")]
    public AVA_State TargetState { get; set; }

    public AVA_StateTransition()
    {
        TargetState = AVA_State.Config;
    }

    public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(input =>
        {
            AVA_StateManager.State = TargetState;
            return input;
        });
    }
}
