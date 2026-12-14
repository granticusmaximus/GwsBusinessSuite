namespace GwsBusinessSuite.Application.Rewire;

// The starting content each person gets a private, editable copy of on first visit. The loops are
// hypotheses to test against real examples, not diagnoses; the exercises are practice prompts, not
// validated treatments.
public static class RewireSeed
{
    public sealed record LoopSeed(string Key, string Name, string Description, string[] Triggers, string Routine,
        string Reward, string Replacement, string Exercise, string Reinforcement);

    public sealed record ExerciseSeed(string Key, string Title, string Category, string Instructions, int Minutes,
        int Difficulty, string Objective, string LoopTags, string CompletionCriteria, string ReflectionQuestions);

    public sealed record ProgramDay(int Day, int Phase, string Title, string Category, string Instructions);

    public sealed record ProgramPhase(int Number, string Name, int FirstDay, int LastDay);

    public sealed record ProgramDefinition(string Key, string Name, string Description, IReadOnlyList<ProgramPhase> Phases, IReadOnlyList<ProgramDay> Days)
    {
        public string PhaseName(int phase) => Phases.FirstOrDefault(p => p.Number == phase)?.Name ?? string.Empty;
    }

    public const string PreparationKey = "preparation-over-execution";
    public const string ScopeKey = "scope-expansion";
    public const string CertaintyKey = "certainty-seeking";

    public static readonly IReadOnlyList<LoopSeed> Loops =
    [
        new(PreparationKey, "Intellectual preparation over execution",
            "A possible tendency to keep researching, planning, comparing or preparing before taking a meaningful action.",
            ["Meeting an unfamiliar problem", "Starting a new project", "Discovering a new technology", "Feeling not prepared enough", "Weighing several ways to build something"],
            "Research → discover more possibilities → keep researching → put off doing it.",
            "Confidence, intellectual satisfaction, feeling prepared, less uncertainty.",
            "Identify the smallest safe, reversible and useful action, and do it before any more optional research.",
            "Spend eight minutes producing a tangible result before any more optional research.",
            "I do not need to understand the entire system to take the next useful step."),
        new(ScopeKey, "Ambition-driven scope expansion",
            "A possible tendency to add requirements, features or objectives before finishing what is already in progress.",
            ["Discovering a new feature", "Meeting an exciting technology", "Imagining future capabilities", "Spotting a chance to improve something", "Feeling unsatisfied with something that already works"],
            "New idea → bigger requirements → more work → scattered attention → more ideas.",
            "Creativity, excitement, stimulation, looking forward to future success.",
            "Capture the idea in a backlog without growing the deliverable you're working on.",
            "Finish one existing deliverable before starting an unrelated improvement.",
            "A completed small system is more valuable than an unfinished perfect system."),
        new(CertaintyKey, "Unnecessary certainty seeking",
            "A possible tendency to keep researching, checking or reconsidering low-risk decisions beyond what their consequences call for.",
            ["Conflicting information", "Incomplete knowledge", "Several reasonable options", "Fear of choosing wrong", "Wanting the optimal answer"],
            "Uncertainty → checking → brief reassurance → more uncertainty → more checking.",
            "Confidence, reassurance, a sense of control, less uncertainty.",
            "Weigh what the decision really risks, set a sufficient evidence threshold, decide, and don't reopen it without meaningful new information.",
            "Make one safe, low-risk, reversible decision without extra checking.",
            "Uncertainty does not automatically mean I am unprepared.")
    ];

    public static readonly IReadOnlyList<string> Categories =
    [
        "Execution", "Prioritization", "Cognitive flexibility", "Behavioral awareness", "Decision-making",
        "Scope management", "Reflection", "Recovery", "Mindfulness", "Habit reinforcement", "Independent problem-solving"
    ];

    public static readonly ProgramDefinition ThirtyDay = new("rewire-30", "Project Rewire — 30-Day Behavioral Development Program",
        "Four phases: notice your patterns, practise replacements, hold them under resistance, then make them your own.",
        [
            new(1, "Self-awareness and baseline", 1, 7),
            new(2, "Behavioral replacement", 8, 14),
            new(3, "Resistance and reinforcement", 15, 21),
            new(4, "Integration and independence", 22, 30)
        ],
        [
            new(1, 1, "Record a real example of a loop", "Behavioral awareness", "Pick one loop that might recur for you and record one real example from the last few days in the journal: the trigger, what you did and what it gave you."),
            new(2, 1, "Catch a trigger before responding", "Behavioral awareness", "Today, notice one trigger before you respond automatically. Name it to yourself, then choose what to do."),
            new(3, 1, "Eight minutes of action before research", "Execution", "Before any optional research, set a timer for eight minutes and produce something tangible: a sketch, a first function, a draft paragraph."),
            new(4, 1, "Name the reward", "Behavioral awareness", "For one unwanted routine, write down what it gives you (comfort, certainty, excitement). Rewards explain why a loop persists."),
            new(5, 1, "Finish one small started task", "Execution", "Choose a small task you've already started and finish it today, even if the result is plain."),
            new(6, 1, "One low-risk decision, no extra checking", "Decision-making", "Make one safe, reversible decision with the information you already have. Note how it turned out."),
            new(7, 1, "Review the week's observations", "Reflection", "Read back this week's check-ins and journal. What did you notice? What surprised you? Write three sentences."),
            new(8, 2, "Define the smallest useful deliverable", "Scope management", "For one active project, write down the smallest version that would be genuinely useful. Keep it to one sentence."),
            new(9, 2, "Capture an idea without pursuing it", "Scope management", "When a new idea arrives today, write it in a backlog and return to what you were doing."),
            new(10, 2, "Rough before polished", "Execution", "Produce a rough, working version of something before polishing any part of it."),
            new(11, 2, "Set a stopping point for research", "Decision-making", "Before researching anything optional, decide in advance when you'll stop: a time limit or a question that, once answered, is enough."),
            new(12, 2, "Write an if-then intention", "Habit reinforcement", "Write one implementation intention for a loop: \"If [trigger], then I will [replacement].\" Use it today."),
            new(13, 2, "Complete before improving", "Scope management", "Finish one task before starting any unrelated improvement, however tempting."),
            new(14, 2, "Review which replacements helped", "Reflection", "Look at this week's interventions. Which replacement behaviours helped? Which didn't? Why might that be?"),
            new(15, 3, "Do one postponed task", "Execution", "Do one manageable task you've been putting off without good reason."),
            new(16, 3, "Leave a working solution alone", "Scope management", "Resist changing something that already works well enough, unless there's a meaningful reason. Note the urge and let it pass."),
            new(17, 3, "Complete a dull but necessary task", "Execution", "Finish one unexciting but necessary task. Notice what it's like to finish without novelty."),
            new(18, 3, "Decide with sufficient evidence", "Decision-making", "Make a reversible decision using the evidence you have. Write down why it was enough."),
            new(19, 3, "Recover from a disrupted plan", "Recovery", "When a plan is disrupted today, take one minute, choose the next useful step and continue without starting over."),
            new(20, 3, "Catch a loop in the wild", "Behavioral awareness", "Recognise a loop in a real situation and try its replacement. Record what happened in the journal."),
            new(21, 3, "Review your interventions", "Reflection", "Review the interventions you tried this week. Which were effective, and in what circumstances?"),
            new(22, 4, "Choose today's most important objective", "Prioritization", "Without outside help, choose the single most important objective for today and work on it first."),
            new(23, 4, "Accept good enough", "Scope management", "Accept a solution that meets the requirements even though it isn't optimal. Ship or settle it."),
            new(24, 4, "Leave a settled decision alone", "Decision-making", "Leave one settled decision alone today unless meaningful new information appears."),
            new(25, 4, "Let one uncertainty stay open", "Cognitive flexibility", "Identify one uncertainty that can safely remain unresolved, and let it."),
            new(26, 4, "Try it yourself first", "Independent problem-solving", "Attempt a manageable problem on your own before seeking optional help or answers."),
            new(27, 4, "Finish without growing the scope", "Scope management", "Complete one small deliverable exactly as defined, without adding to it."),
            new(28, 4, "Enjoy something without optimising it", "Recovery", "Spend intentional time on something you enjoy, without measuring or improving it."),
            new(29, 4, "Remember acting on incomplete information", "Reflection", "Recall a time acting with incomplete information produced a useful result. Write what made it work."),
            new(30, 4, "Program review and maintenance plan", "Reflection", "Review the whole program: what changed, what helped, what didn't. Choose the two or three practices you'll keep, and enrol in maintenance if you'd like.")
        ]);

    public static readonly ProgramDefinition Maintenance = new("rewire-maintenance", "Project Rewire — 14-Day Maintenance",
        "A lighter two-week rotation of the practices that keep the replacements in use.",
        [new(1, "Maintenance week 1", 1, 7), new(2, "Maintenance week 2", 8, 14)],
        Enumerable.Range(0, 2).SelectMany(week => new[]
        {
            ("Smallest action before research", "Execution", "Before optional research, take the smallest safe, useful action."),
            ("Capture, don't chase", "Scope management", "Put new ideas in the backlog and return to the current deliverable."),
            ("One low-risk decision", "Decision-making", "Make one safe, reversible decision without extra checking."),
            ("Finish one started thing", "Execution", "Finish one small task you've already started."),
            ("Notice a trigger", "Behavioral awareness", "Catch one trigger before responding automatically."),
            ("Unoptimised enjoyment", "Recovery", "Spend time on something you enjoy without improving or measuring it."),
            ("Weekly look back", "Reflection", "Review the week's check-ins and journal; choose one focus for next week.")
        }.Select((d, i) => new ProgramDay(week * 7 + i + 1, week + 1, d.Item1, d.Item2, d.Item3))).ToList());

    public static readonly IReadOnlyList<ProgramDefinition> Programs = [ThirtyDay, Maintenance];

    public static ProgramDefinition? Program(string key) => Programs.FirstOrDefault(p => p.Key == key);

    // The library: each 30-day exercise, plus a few practices the program doesn't schedule.
    public static readonly IReadOnlyList<ExerciseSeed> Exercises = BuildExercises();

    private static List<ExerciseSeed> BuildExercises()
    {
        var list = ThirtyDay.Days.Select(d => new ExerciseSeed($"day-{d.Day}", d.Title, d.Category, d.Instructions, d.Category == "Reflection" ? 15 : 10,
            d.Phase switch { 1 => 1, 2 or 3 => 2, _ => 3 }, ObjectiveFor(d.Category), TagsFor(d.Category),
            "You did it once and noted what happened.", "What happened? What did you notice before, during and after?")).ToList();
        list.AddRange(
        [
            new("extra-breath", "Three slow breaths before switching", "Mindfulness", "Before switching task or opening a new tab, take three slow breaths and ask: is this what I meant to do next?", 2, 1,
                "Create a pause between impulse and action.", "", "You paused at least once before switching.", "Did the pause change what you did next?"),
            new("extra-body-scan", "Two-minute body check", "Mindfulness", "Sit still for two minutes and notice tension, energy and breathing without changing anything.", 2, 1,
                "Notice your state before choosing how to work.", "", "Two minutes of noticing.", "What did you notice? Did it change your plan?"),
            new("extra-reset", "Kind reset after a hard hour", "Recovery", "After an unproductive stretch, write one sentence about what happened without judging it, then pick the next small step.", 5, 1,
                "Recover without shame and restart small.", "", "One sentence and one next step.", "How did it feel to restart small?"),
            new("extra-priorities", "Top three, then one", "Prioritization", "List three candidate priorities, then circle the one that matters most today and start it.", 5, 1,
                "Choose deliberately rather than by novelty.", PreparationKey + "," + ScopeKey, "One priority chosen and started.", "Why that one?"),
            new("extra-reframe", "Another reasonable view", "Cognitive flexibility", "Take one thought that's pushing you to keep preparing, and write another reasonable way to see the situation.", 5, 2,
                "Loosen rigid thinking.", CertaintyKey, "One alternative view written.", "Which view is more useful right now?"),
            new("extra-stuck", "Ten minutes stuck before asking", "Independent problem-solving", "When stuck on a manageable problem, give it ten focused minutes on your own before searching or asking.", 10, 2,
                "Build confidence in your own problem-solving.", PreparationKey, "Ten minutes of your own attempt.", "What did you work out yourself?")
        ]);
        return list;
    }

    private static string ObjectiveFor(string category) => category switch
    {
        "Execution" => "Act before you feel fully ready.",
        "Scope management" => "Finish what's defined before expanding it.",
        "Decision-making" => "Decide at a sufficient evidence threshold.",
        "Behavioral awareness" => "Notice the pattern as it happens.",
        "Reflection" => "Learn from your own records.",
        "Recovery" => "Recover and continue without starting over.",
        "Prioritization" => "Choose the most important thing deliberately.",
        "Cognitive flexibility" => "Tolerate uncertainty and other views.",
        "Independent problem-solving" => "Trust your own first attempt.",
        _ => "Make the replacement behaviour a habit."
    };

    private static string TagsFor(string category) => category switch
    {
        "Execution" => PreparationKey,
        "Scope management" => ScopeKey,
        "Decision-making" or "Cognitive flexibility" => CertaintyKey,
        _ => string.Empty
    };
}
