// AVA_TrialManager.cs
// Manages trial-level states during an experiment. Only active when
// AVA_ArenaManager.State == Experiment.
//
// Two ways to read state:
//   1. Static fields: AVA_TrialManager.State, .TrialIndex, etc. (direct, any node)
//   2. Observable: drop an AVA_TrialStateSource node into the workflow and subscribe
//      to state changes using standard Bonsai operators (Condition, Where, etc.)
//
// State transitions are flexible: any state can transition to any other state,
// allowing different trial structures for different studies.
//
// For top-level workflow state (Config, Idle, Experiment), see AVA_ArenaManager.
// For experiment lifecycle (None, Loading, Ready, Running), see AVA_ExperimentManager.
//
// @hamid

using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Bonsai;

public enum AVA_TrialState
{
    None,               // No active trial (experiment not yet started or between sessions)
    Baseline,           // Recording baseline activity before trial events begin
    WaitForTrigger,     // Waiting for trigger event (e.g. mouse enters trigger zone)
    Staging,            // Staging a stimulus pattern (e.g. loading LED pattern before display)
    CueOn,              // Cue is active (e.g. a cueing stimulus that precedes a separate stimulus)
    ICI,                // Inter-cue interval (time period between separate cues)
    StimulusOn,         // Stimulus is active (e.g. LEDs on)
    ISI,                // Inter-stimulus interval (time period between separate stimuli)
    Delay,              // Delay period (e.g. response delay, memory delay)
    WaitForDetection,   // Waiting for detection event (e.g. camera-based pose detection)
    WaitForResponse,    // Waiting for response (e.g. lick detection)
    Reward,             // Reward is being dispensed (e.g. water valve open)
    Error,              // Incorrect response detected (e.g. wrong port licked)
    Feedback,           // Feedback delivery (e.g. tone, visual cue indicating outcome)
    Timeout,            // Animal failed to respond within allowed window (missed trial)
    Catch,              // Catch/probe period with altered or absent contingencies
    ITI,                // Inter-trial interval (flexible timer, possibly with jitter)
    Complete            // All trials finished (also triggers AVA_ExperimentState.Complete)
}

public static class AVA_TrialManager
{
    private static AVA_TrialState _state;
    private static int _trialIndex;
    private static int _totalTrials;
    private static string _currentTrialType;
    private static string _rewardTile;

    private static BehaviorSubject<AVA_TrialState> _stateSubject =
        new BehaviorSubject<AVA_TrialState>(AVA_TrialState.None);

    // Observable stream of state changes — AVA_TrialStateSource subscribes to this
    public static IObservable<AVA_TrialState> StateChanged
    {
        get { return _stateSubject; }
    }

    public static AVA_TrialState State
    {
        get { return _state; }
        set
        {
            AVA_TrialState previous = _state;
            _state = value;
            _stateSubject.OnNext(value);
            Console.WriteLine(
                String.Format("TrialState: {0} -> {1} (trial {2}/{3})",
                    previous, _state, _trialIndex, _totalTrials));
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
        _state = AVA_TrialState.None;
        _trialIndex = 0;
        _totalTrials = 0;
        _currentTrialType = "";
        _rewardTile = "";
        _stateSubject.OnNext(AVA_TrialState.None);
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


// Source node that emits the current trial state whenever it changes.
// Drop this into the workflow and use Condition, Where, etc. downstream.
//
// Example — gate on a specific state:
//   AVA_TrialStateSource → Condition (it == WaitForTrigger) → ...
//
// Or use WithLatestFrom to check the current state before acting:
//   SomeEvent → WithLatestFrom(AVA_TrialStateSource) → Condition (it.Item2 == WaitForTrigger)

[Description("Emits the current trial state whenever it changes. Subscribe to gate or monitor trial state.")]
public class AVA_TrialStateSource : Source<AVA_TrialState>
{
    public override IObservable<AVA_TrialState> Generate()
    {
        return AVA_TrialManager.StateChanged;
    }
}


// Transition node: sets AVA_TrialManager.State to a configurable target state.
// Wire any event into this to trigger a state transition. The input is passed
// through unchanged, so you can chain further actions after the transition.
//
// Examples:
//   LickDetected → AVA_TrialStateTransition (TargetState: Reward) → valve logic
//   Timer → AVA_TrialStateTransition (TargetState: ITI) → LED blackout
//   AVA_TrialStateSource → Condition → AVA_TrialStateTransition → ...

[Description("Transitions the trial state machine to the specified state. Accepts any input type and passes it through.")]
public class AVA_TrialStateTransition : Combinator
{
    [Description("The state to transition to.")]
    public AVA_TrialState TargetState { get; set; }

    public AVA_TrialStateTransition()
    {
        TargetState = AVA_TrialState.None;
    }

    public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
    {
        return source.Select(input =>
        {
            AVA_TrialManager.State = TargetState;
            return input;
        });
    }
}


// Source node that emits a formatted trial-info string on every state change.
// Reads state, trial index, total trials, and trial type from AVA_TrialManager.
// Wire into AVA_HUDtext for live HUD display.
//
// Wiring:
//   AVA_TrialInfo → AVA_HUDtext → CombineLatest → AVA_HUD
//
// Format placeholders:
//   {0}=TrialIndex  {1}=TotalTrials  {2}=State  {3}=TrialType  {4}=RewardTile

[Description("Emits a formatted trial-info string on every state change. Wire into AVA_HUDtext for HUD display.")]
public class AVA_TrialInfo : Source<string>
{
    private string _format;

    public AVA_TrialInfo()
    {
        _format = "Trial {0}/{1}  State: {2}";
    }

    [Description("Format string. {0}=TrialIndex, {1}=TotalTrials, {2}=State, {3}=TrialType, {4}=RewardTile.")]
    public string Format
    {
        get { return _format; }
        set { _format = value; }
    }

    public override IObservable<string> Generate()
    {
        return AVA_TrialManager.StateChanged.Select(state =>
            String.Format(_format,
                AVA_TrialManager.TrialIndex,
                AVA_TrialManager.TotalTrials,
                state,
                AVA_TrialManager.CurrentTrialType ?? "",
                AVA_TrialManager.RewardTile ?? ""));
    }
}
