// AVA_TrialManager.cs
// Manages trial-level phases during an experiment. Only active when
// AVA_StateManager.State == Experiment.
//
// Two ways to read state:
//   1. Static fields: AVA_TrialManager.Phase, .TrialIndex, etc. (direct, any node)
//   2. Observable: drop an AVA_TrialPhaseSource node into the workflow and subscribe
//      to phase changes using standard Bonsai operators (Condition, Where, etc.)
//
// Phase transitions are flexible: any phase can transition to any other phase,
// allowing different trial structures for different studies.
//
// For top-level workflow state (Config, Idle, Experiment), see AVA_StateManager.
//
// @hamid

using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bonsai;

public enum AVA_TrialPhase
{
    None,            // No active trial (experiment not yet started or between sessions)
    Baseline,        // Recording baseline activity before trial events begin
    WaitForTrigger,  // Waiting for trigger event (e.g. mouse enters trigger zone)
    Staging,         // Staging a stimulus pattern (e.g. loading LED pattern before display)
    CueOn,           // Cue is active (e.g. a cueing stimulus that precedes a separate stimulus)
    ICI,             // Inter-cue interval (time period between separate cues)
    StimulusOn,      // Stimulus is active (e.g. LEDs on)
    ISI,             // Inter-stimulus interval (time period between separate stimuli)
    Delay,           // Delay period (e.g. response delay, memory delay)
    WaitForResponse, // Waiting for response (e.g. lick detection)
    Reward,          // Reward is being dispensed (e.g. water valve open)
    Error,           // Incorrect response detected (e.g. wrong port licked)
    Feedback,        // Feedback delivery (e.g. tone, visual cue indicating outcome)
    Timeout,         // Animal failed to respond within allowed window (missed trial)
    Catch,           // Catch/probe period with altered or absent contingencies
    ITI,             // Inter-trial interval (flexible timer, possibly with jitter)
    Complete         // All trials finished
}

public static class AVA_TrialManager
{
    private static AVA_TrialPhase _phase;
    private static int _trialIndex;
    private static int _totalTrials;
    private static string _currentTrialType;
    private static string _rewardTile;

    private static BehaviorSubject<AVA_TrialPhase> _phaseSubject =
        new BehaviorSubject<AVA_TrialPhase>(AVA_TrialPhase.None);

    // Observable stream of phase changes — AVA_TrialPhaseSource subscribes to this
    public static IObservable<AVA_TrialPhase> PhaseChanged
    {
        get { return _phaseSubject; }
    }

    public static AVA_TrialPhase Phase
    {
        get { return _phase; }
        set
        {
            AVA_TrialPhase previous = _phase;
            _phase = value;
            _phaseSubject.OnNext(value);
            Console.WriteLine(
                String.Format("TrialState: {0} -> {1} (trial {2}/{3})",
                    previous, _phase, _trialIndex, _totalTrials));
        }
    }

    public static int TrialIndex
    {
        get { return _trialIndex; }
    }

    public static int TotalTrials
    {
        get { return _totalTrials; }
    }

    public static string CurrentTrialType
    {
        get { return _currentTrialType; }
    }

    public static string RewardTile
    {
        get { return _rewardTile; }
    }

    public static bool IsComplete
    {
        get { return _trialIndex >= _totalTrials; }
    }

    public static void Reset()
    {
        _phase = AVA_TrialPhase.None;
        _trialIndex = 0;
        _totalTrials = 0;
        _currentTrialType = "";
        _rewardTile = "";
        _phaseSubject.OnNext(AVA_TrialPhase.None);
        Console.WriteLine("TrialManager: Reset to None");
    }

    public static void Reset(int totalTrials)
    {
        Reset();
        _totalTrials = totalTrials;
    }

    public static void SetTrial(int index, string trialType, string rewardTile)
    {
        _trialIndex = index;
        _currentTrialType = trialType;
        _rewardTile = rewardTile;
    }
}


// Source node that emits the current trial phase whenever it changes.
// Drop this into the workflow and use Condition, Where, etc. downstream.
//
// Example — gate on a specific phase:
//   AVA_TrialPhaseSource → Condition (it == WaitForTrigger) → ...
//
// Or use WithLatestFrom to check the current phase before acting:
//   SomeEvent → WithLatestFrom(AVA_TrialPhaseSource) → Condition (it.Item2 == WaitForTrigger)

[Description("Emits the current trial phase whenever it changes. Subscribe to gate or monitor trial state.")]
public class AVA_TrialPhaseSource : Source<AVA_TrialPhase>
{
    public override IObservable<AVA_TrialPhase> Generate()
    {
        return AVA_TrialManager.PhaseChanged;
    }
}


// Transition node: sets AVA_TrialManager.Phase to a configurable target phase.
// Wire any event into this to trigger a phase transition. The input is passed
// through unchanged, so you can chain further actions after the transition.
//
// Examples:
//   LickDetected → AVA_TrialPhaseTransition (TargetPhase: Reward) → valve logic
//   Timer → AVA_TrialPhaseTransition (TargetPhase: ITI) → LED blackout
//   AVA_TrialPhaseSource → Condition → AVA_TrialPhaseTransition → ...

[Description("Transitions the trial state machine to the specified phase. Accepts any input type and passes it through.")]
public class AVA_TrialPhaseTransition : Combinator
{
    [Description("The phase to transition to.")]
    public AVA_TrialPhase TargetPhase { get; set; }

    public AVA_TrialPhaseTransition()
    {
        TargetPhase = AVA_TrialPhase.None;
    }

    public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(input =>
        {
            AVA_TrialManager.Phase = TargetPhase;
            return input;
        });
    }
}


// Source node that emits a formatted trial-info string on every phase change.
// Reads phase, trial index, total trials, and trial type from AVA_TrialManager.
// Wire into AVA_HUDtext for live HUD display.
//
// Wiring:
//   AVA_TrialInfo → AVA_HUDtext → CombineLatest → AVA_HUD
//
// Format placeholders:
//   {0}=TrialIndex  {1}=TotalTrials  {2}=Phase  {3}=TrialType  {4}=RewardTile

[Description("Emits a formatted trial-info string on every phase change. Wire into AVA_HUDtext for HUD display.")]
public class AVA_TrialInfo : Source<string>
{
    private string _format;

    public AVA_TrialInfo()
    {
        _format = "Trial {0}/{1}  Phase: {2}";
    }

    [Description("Format string. {0}=TrialIndex, {1}=TotalTrials, {2}=Phase, {3}=TrialType, {4}=RewardTile.")]
    public string Format
    {
        get { return _format; }
        set { _format = value; }
    }

    public override IObservable<string> Generate()
    {
        return AVA_TrialManager.PhaseChanged.Select(phase =>
            String.Format(_format,
                AVA_TrialManager.TrialIndex,
                AVA_TrialManager.TotalTrials,
                phase,
                AVA_TrialManager.CurrentTrialType ?? "",
                AVA_TrialManager.RewardTile ?? ""));
    }
}
