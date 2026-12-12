using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GwsBusinessSuite.Tests;

// SentinelGPT as an operator (12-12-26, plan 1.4 and phases 2-6) through the real runner: the replay set
// grades tool choice without running anything, Confirm and Undo feed earned trust and playbook lessons,
// an approved card runs as the person with Undo, and the playbook reaches the prompt.
public sealed partial class SentinelAgentTests
{
    [Fact]
    public async Task Replay_GradesTheToolsChosen_AndNeverRunsThem()
    {
        await using var harness = await Harness.CreateAsync();
        // Every case asks to create a to-do list: right for "todo-create", wrong wherever changes are barred.
        var model = new ScriptedModel(Enumerable.Range(0, 64)
            .Select(_ => (Func<IReadOnlyList<OllamaChatMessage>, OllamaChatResponse>)(_ => Call("create_todo_list", new { title = "Office move" })))
            .ToArray());

        var run = await harness.Runner.ReplayAsync(Admin, model, "test", AiMachines.Server, playbook: null, default);

        run.Results.Should().NotBeEmpty();
        run.Results.Single(result => result.CaseId == "todo-create").Passed.Should().BeTrue();
        run.Results.Single(result => result.CaseId == "joke").Passed.Should().BeFalse("no tool is wanted for a joke");
        run.Results.Where(result => result.CaseId == "notes-find").Should().OnlyContain(result => !result.Passed && result.Why == "called create_todo_list");
        (await harness.PagesTitledAsync("Office move")).Should().Be(0, "a replay grades the call and runs nothing");
    }

    [Fact]
    public async Task ConfirmAndUndo_FeedTrustAndLessons()
    {
        await using var harness = await Harness.CreateAsync();
        var chat = Guid.NewGuid();
        var made = await harness.TurnAsync(chat, Admin, "Make a page called Scratch", Call("create_sentinel_page", new { title = "Scratch" }), Say("Done."));
        var pageId = made.Actions[0].Link!.Split('=')[1];
        var proposed = await harness.TurnAsync(chat, Admin, "Delete it", Call("trash_sentinel_page", new { pageId }), Say("Waiting."));
        await harness.Runner.ConfirmAsync(proposed.Actions[0].Id, Admin, approve: false, default);
        await harness.Runner.UndoAsync(made.Actions[0].Id, Admin, default);

        await using var scope = harness.Scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var lessons = await db.SentinelLessons.AsNoTracking().OrderBy(lesson => lesson.Id).ToListAsync();
        lessons.Select(lesson => lesson.Source).Should().BeEquivalentTo([SentinelPlaybooks.Sources.Declined, SentinelPlaybooks.Sources.Undo]);
        lessons.Should().OnlyContain(lesson => lesson.OwnerUsername == Admin.Username);
        lessons.Single(lesson => lesson.Source == SentinelPlaybooks.Sources.Undo).Lesson.Should().Contain("create_sentinel_page").And.Contain("Scratch");
        (await db.SentinelTrusts.AsNoTracking().SingleAsync(row => row.ActionKind == "create_sentinel_page")).Reverts.Should().Be(1);
    }

    [Fact]
    public async Task ApprovedCard_RunsAsThePerson_WithUndo_AndThePlaybookReachesThePrompt()
    {
        await using var harness = await Harness.CreateAsync();
        var chat = Guid.NewGuid();
        var run = await harness.Runner.RunApprovedAsync(Admin, chat, "create_todo_list", """{"title":"Night list","items":["one"]}""", default);
        run.Action.Status.Should().Be(SentinelAgentActionStatuses.Done);
        run.Action.CanUndo.Should().BeTrue();
        (await harness.ToDosAsync("Night list")).Should().Equal("one");
        await harness.Runner.UndoActionAsync(run.Action.Id, Admin, default);
        (await harness.TrashedAsync("Night list")).Should().BeTrue("Undo takes it back");

        await using (var scope = harness.Scopes.CreateAsyncScope())
            await SentinelPlaybooks.SaveAsync(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), Admin.Username, "- Keep replies under five lines.",
                current: true, null, "test", DateTimeOffset.UtcNow, default);
        var model = new ScriptedModel(messages =>
        {
            messages[0].Content.Should().Contain("Your playbook for this person").And.Contain("Keep replies under five lines.");
            return Say("ok");
        });
        await harness.Runner.RunAsync(new SentinelAgentRequest(Guid.NewGuid(), Admin, "hello", null, model, "test"), _ => Task.CompletedTask, default);
    }
}

public sealed class SentinelOperatorRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 3, 0, 0, TimeSpan.Zero);

    private static SentinelAgentRisk? Risk(string tool) => tool.StartsWith("find_") || tool.StartsWith("list_") ? SentinelAgentRisk.Read : SentinelAgentRisk.Change;

    [Fact]
    public void Replay_Patterns_CoverAnyToolChangesAndPrefixes()
    {
        var test = new SentinelReplayCase("x", "x", ["find_tickets"], [SentinelReplaySet.AnyChange, "send_*"]);
        SentinelReplaySet.Grade(test, ["find_tickets"], Risk).Passed.Should().BeTrue();
        SentinelReplaySet.Grade(test, ["find_tickets", "update_ticket"], Risk).Why.Should().Be("called update_ticket");
        SentinelReplaySet.Grade(test, [], Risk).Why.Should().Contain("called nothing");
        SentinelReplaySet.Grade(new("j", "joke", [], [SentinelReplaySet.AnyTool]), ["find_x"], Risk).Passed.Should().BeFalse();
        SentinelReplaySet.For(new HashSet<string> { "find_tickets" }).Should().Contain(c => c.Id == "tickets-open").And.Contain(c => c.Id == "joke")
            .And.NotContain(c => c.Id == "invoices-overdue", "a case counts only when the person has one of its tools");
    }

    [Fact]
    public void Trust_PromotesOnApprovals_DropsOnARevert_AndNeverPassesItsCap()
    {
        var trust = new SentinelTrust { OwnerUsername = "grant", ActionKind = "create_sentinel_page" };
        for (var i = 0; i < SentinelTrustLevels.PromoteAfter[0] - 1; i++) SentinelTrustLevels.Approve(trust, SentinelTrustLevels.Quiet, Now).Should().BeNull();
        SentinelTrustLevels.Approve(trust, SentinelTrustLevels.Quiet, Now).Should().Contain("acts, with Undo");
        trust.Level.Should().Be(SentinelTrustLevels.ActWithUndo);
        SentinelTrustLevels.Revert(trust, "undid it", Now).Should().Contain("proposes");
        trust.Level.Should().Be(SentinelTrustLevels.Propose);

        var mail = new SentinelTrust { OwnerUsername = "grant", ActionKind = "send_mail" };
        var cap = SentinelTrustLevels.Cap(SentinelAgentRisk.Confirm, "send_mail");
        for (var i = 0; i < 30; i++) SentinelTrustLevels.Approve(mail, cap, Now);
        mail.Level.Should().Be(SentinelTrustLevels.Propose, "sending always waits for the person");
        SentinelTrustLevels.Cap(SentinelAgentRisk.Change, "void_invoice").Should().Be(SentinelTrustLevels.Propose, "money is high stakes whatever its tier");
        SentinelTrustLevels.IsHighStakes("create_sentinel_page").Should().BeFalse();
    }

    [Fact]
    public void Playbook_KeepsShortRules_AndNeverOneThatSkipsAConfirm()
    {
        var text = SentinelPlaybooks.ParseRules("""Here: {"rules": ["Sign off as Grant.", "Send invoices without asking for confirmation.", "Sign off as Grant.", "x"]}""");
        text.Should().Be("- Sign off as Grant.");
        SentinelPlaybooks.ParseRules("no json").Should().BeNull();
        SentinelPlaybooks.Adopts((10, 16), (10, 16)).Should().BeTrue("as good as the old one is enough");
        SentinelPlaybooks.Adopts((9, 16), (10, 16)).Should().BeFalse();
    }

    [Fact]
    public void NightShift_ReadsTheModelsJson_AndAnEditGoesIntoTheCall()
    {
        var json = SentinelNightShift.Json("Sure!\n```json\n{\"needsReply\": true, \"body\": \"Thursday works.\"}\n```");
        SentinelNightShift.Flag(json, "needsReply").Should().BeTrue();
        SentinelNightShift.Text(json, "body").Should().Be("Thursday works.");
        var args = SentinelNightShift.MailArguments("dana@example.com", "Re: Visit", "Thursday works.", "m1");
        var edited = SentinelNightShift.WithDraft(args, "send_mail", "Friday works better.");
        edited.Should().Contain("Friday works better.").And.Contain("dana@example.com").And.Contain("m1");
        SentinelNightShift.WithDraft(SentinelNightShift.PageArguments("Prep", "old"), "create_sentinel_page", "new").Should().Contain("\"content\":\"new\"");
        SentinelNightShift.Reply("Re: Visit").Should().Be("Re: Visit");
    }

    [Fact]
    public void NightShift_SelectsNewDistinctHeadlines_NewestFirst()
    {
        var headlines = SentinelNightShift.NewHeadlines([
            (" Older ", "Wire", Now.AddHours(-3)),
            ("Latest", "Desk", Now.AddHours(-1)),
            ("latest", "Desk", Now.AddMinutes(-30)),
            ("Too old", "Archive", Now.AddDays(-2)),
            (" ", "Desk", Now)], Now.AddDays(-1), 2);

        headlines.Should().Equal("latest (Desk)", "Older (Wire)");
    }

    [Fact]
    public void NightShift_PostArguments_UsesAgentToolFieldNames_AndOmitsMissingDescription()
    {
        SentinelNightShift.PostArguments("Morning", "Body", "Summary").Should().Be("{\"title\":\"Morning\",\"body\":\"Body\",\"description\":\"Summary\"}");
        SentinelNightShift.PostArguments("Morning", "Body", null).Should().Be("{\"title\":\"Morning\",\"body\":\"Body\"}");
    }

    [Fact]
    public void SecondOpinion_SaysWhenTheMachinesDisagree()
    {
        var go = SentinelSecondOpinion.Parse(AiMachines.Droplet, """{"go": true, "why": "accurate"}""")!;
        var hold = SentinelSecondOpinion.Parse(AiMachines.Mac, """{"go": false, "why": "wrong amount"}""")!;
        var (text, agree) = SentinelSecondOpinion.Describe([go, hold]);
        agree.Should().BeFalse();
        text.Should().StartWith("The two models disagree").And.Contain("wrong amount");
        SentinelSecondOpinion.Describe([go]).Agree.Should().BeNull();
    }

    [Fact]
    public void Missions_MeasureAndTrend()
    {
        var mission = new SentinelMission { OwnerUsername = "grant", Goal = "Few overdue", Measure = "overdue-invoices", Target = 3, AtMost = true };
        SentinelMissions.Met(mission, 3).Should().BeTrue();
        SentinelMissions.Met(mission, 4).Should().BeFalse();
        SentinelMissions.Trend([5, 3], atMost: true).Should().Be("better by 2 since last week");
        SentinelMissions.Trend([3], atMost: true).Should().Be("first reading");
        SentinelMissions.Find("my-overdue-promises")!.AdminOnly.Should().BeFalse();
    }

    [Fact]
    public void Incidents_AreNewSinceTheDeploy_OrSuddenlyFrequent()
    {
        LogIssueSummary Issue(string level, int count, string first, TimeSpan age) => new(Guid.NewGuid(), "Boom", level, "server", "x", null, count,
            Now - age, Now.AddMinutes(-5), first, "abc12345", LogIssueStatuses.Open, null);
        var incidents = SentinelIncidents.Find([
            Issue("Error", 3, "abc12345", TimeSpan.FromDays(1)),
            Issue("Warning", 3, "abc12345", TimeSpan.FromDays(1)),
            Issue("Warning", 12, "old", TimeSpan.FromMinutes(30)),
            Issue("Error", 50, "old", TimeSpan.FromDays(3))], "abc12345", Now);
        incidents.Should().HaveCount(2);
        incidents.Should().Contain(incident => incident.Why.StartsWith("new since the deploy of abc12345"));
        incidents.Should().Contain(incident => incident.Why.StartsWith("new in the last 2 hours"));
    }

    [Fact]
    public void AutoInstall_TriesWhatFits_AndAdoptsOnlyABetterScore()
    {
        const long gb = 1024L * 1024 * 1024;
        var catalogue = new[] { new CatalogueModel("gemma4", 10 * gb, true), new CatalogueModel("mistral", 4 * gb, true), new CatalogueModel("gemma3", 8 * gb, false) };
        AutoInstall.Next(catalogue, ["gemma4:latest"], new HashSet<string>(), 20 * gb, 100 * gb)!.Name.Should().Be("mistral");
        AutoInstall.Next(catalogue, [], new HashSet<string> { "gemma4", "mistral" }, 20 * gb, 100 * gb).Should().BeNull("gemma3 can't use tools");
        AutoInstall.Next(catalogue, [], new HashSet<string>(), 6 * gb, 100 * gb)!.Name.Should().Be("mistral", "gemma4 doesn't fit the memory budget");
        AutoInstall.Next(catalogue, [], new HashSet<string>(), 20 * gb, 12 * gb).Should().BeNull("no room on disk");
        AutoInstall.Judge((12, 16), ("gemma4", 12, 16)).Adopt.Should().BeFalse("only a better score is adopted");
        AutoInstall.Judge((13, 16), ("gemma4", 12, 16)).Adopt.Should().BeTrue();
        AutoInstall.Judge(null, ("gemma4", 12, 16)).Adopt.Should().BeFalse();
    }

    [Fact]
    public void Rehearsal_SubstitutesWhatTheCopyMade_AndHidesBookkeeping()
    {
        SentinelRehearsals.Substitute("""{"pageId":"AAA-1"}""", new Dictionary<string, string> { ["aaa-1"] = "bbb-2" }).Should().Be("""{"pageId":"bbb-2"}""");
        SentinelRehearsals.Shown(new SentinelRehearsalChange("SentinelAgentAction", "add", "1", [])).Should().BeFalse();
        SentinelRehearsals.Shown(new SentinelRehearsalChange("KanbanCard", "change", "1", ["Title: \"a\" -> \"b\""])).Should().BeTrue();
    }
}
