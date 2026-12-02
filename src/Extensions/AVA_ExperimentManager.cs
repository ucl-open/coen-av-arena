// AVA_ExperimentManager.cs
// Mid-level experiment lifecycle manager. Sits between the arena-level
// AVA_ArenaManager (Config/Idle/Experiment) and the trial-level
// AVA_TrialManager (Baseline/WaitForTrigger/StimulusOn/...).
//
// Tracks whether an experiment has been loaded, validated, and started,
// and whether it is running, paused, or complete.
//
// Typical lifecycle:
//   None → Loading → Ready → Running → Complete
//                              ↕
//                           Paused
//
// Reset is called automatically by AVA_ArenaManager.Reset() on workflow
// startup, so static fields don't carry over from a previous run.
//
// @hamid

using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bonsai;

public enum AVA_ExperimentState
{
    None,       // No experiment loaded
    Loading,    // Loading experiment files (CSV, validation in progress)
    Ready,      // Experiment loaded and validated, waiting to start
    Running,    // Experiment in progress (trials managed by AVA_TrialManager)
    Paused,     // Experiment paused mid-session
    Complete,   // All trials finished
    Error       // Experiment-level error (e.g. validation failure)
}

public static class AVA_ExperimentManager
{
    private static AVA_ExperimentState _state;

    private static BehaviorSubject<AVA_ExperimentState> _stateSubject =
        new BehaviorSubject<AVA_ExperimentState>(AVA_ExperimentState.None);

    // Observable stream of experiment state changes
    public static IObservable<AVA_ExperimentState> StateChanged
    {
        get { return _stateSubject; }
    }

    public static AVA_ExperimentState State
    {
        get { return _state; }
        set
        {
            AVA_ExperimentState previous = _state;
            _state = value;
            _stateSubject.OnNext(value);
            Console.WriteLine(
                String.Format("ExperimentState: {0} -> {1}", previous, _state));
        }
    }

    // Resets the experiment state to None.
    // Called by AVA_ArenaManager.Reset() on workflow startup.
    public static void Reset()
    {
        _state = AVA_ExperimentState.None;
        _stateSubject.OnNext(AVA_ExperimentState.None);
        Console.WriteLine("ExperimentManager: Reset to None");
    }
}


// Source node that emits the current experiment state whenever it changes.
//
// Example — gate on Ready state:
//   AVA_ExperimentStateSource → Condition (it == Ready) → ...
//
// Or use WithLatestFrom to check state before acting:
//   KeyDown(Tab) → WithLatestFrom(AVA_ExperimentStateSource) → Condition (it.Item2 == Ready)

[Description("Emits the current experiment state whenever it changes.")]
public class AVA_ExperimentStateSource : Source<AVA_ExperimentState>
{
    public override IObservable<AVA_ExperimentState> Generate()
    {
        return AVA_ExperimentManager.StateChanged;
    }
}


// Transition node: sets AVA_ExperimentManager.State to a configurable target.
// Accepts any input type and passes it through.
//
// Examples:
//   KeyDown(L) → load CSV → validate → AVA_ExperimentStateTransition (Ready)
//   KeyDown(Tab) → AVA_ExperimentStateTransition (Running)
//   AllTrialsComplete → AVA_ExperimentStateTransition (Complete)

[Description("Transitions the experiment state. Accepts any input type and passes it through.")]
public class AVA_ExperimentStateTransition : Combinator
{
    [Description("The experiment state to transition to.")]
    public AVA_ExperimentState TargetState { get; set; }

    public AVA_ExperimentStateTransition()
    {
        TargetState = AVA_ExperimentState.None;
    }

    public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(input =>
        {
            AVA_ExperimentManager.State = TargetState;
            return input;
        });
    }
}
