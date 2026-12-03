using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Wiki;

namespace GwsBusinessSuite.Tests;

// F-283 sidebar sections, F-012 tabs and F-011 saved layouts (03-12-26), kept per person as
// small JSON objects in UserPreferences.
public sealed class SentinelLayoutPreferencesTests
{
    [Fact]
    public void Sidebar_ShouldKeepTheChosenOrderAndHiddenSections_AndAddSectionsItDidntKnow()
    {
        var layout = SentinelSidebarSections.Parse("""{"order":["recent","nonsense","favorites","recent"],"hidden":["mentions","bogus"]}""");
        layout.Order.Take(2).Should().Equal("recent", "favorites");
        layout.Order.Should().BeEquivalentTo(SentinelSidebarSections.Default, "unknown names drop out and missing sections are appended");
        layout.Visible.Should().NotContain("mentions");

        layout = SentinelSidebarSections.Move(layout, "favorites", -1);
        layout.Order[0].Should().Be("favorites");
        SentinelSidebarSections.Move(layout, "favorites", -1).Should().BeSameAs(layout, "the first can't move further up");
        layout = SentinelSidebarSections.Toggle(layout, "mentions", true);

        var again = SentinelSidebarSections.Parse(SentinelSidebarSections.Serialize(layout));
        again.Order.Should().Equal(layout.Order);
        again.Hidden.Should().BeEmpty();
        SentinelSidebarSections.Parse("not json").Order.Should().Equal(SentinelSidebarSections.Default);
    }

    [Fact]
    public void Tabs_ShouldOpenOncePerItem_CapTheCount_AndCloseToTheNeighbour()
    {
        var a = new SentinelTab(Guid.NewGuid(), false);
        var b = new SentinelTab(Guid.NewGuid(), true);
        var c = new SentinelTab(Guid.NewGuid(), false);
        var tabs = SentinelTabs.Open(SentinelTabs.Open(SentinelTabs.Open([], a), b), c);
        SentinelTabs.Open(tabs, b).Should().BeSameAs(tabs);

        var (left, next) = SentinelTabs.Close(tabs, b, active: b);
        left.Should().Equal(a, c);
        next.Should().Be(c, "the right-hand neighbour shows next");
        SentinelTabs.Close(tabs, c, active: c).Next.Should().Be(b, "the last tab falls back to its left");
        SentinelTabs.Close(tabs, a, active: c).Next.Should().BeNull("closing a tab in the background changes nothing on screen");

        var many = Enumerable.Range(0, 20).Aggregate((IReadOnlyList<SentinelTab>)[], (list, _) => SentinelTabs.Open(list, new SentinelTab(Guid.NewGuid(), false)));
        many.Should().HaveCount(SentinelTabs.MaxTabs);

        SentinelTabs.ParseTabs(SentinelTabs.SerializeTabs(tabs)).Should().Equal(tabs);
        SentinelTabs.ParseTabs("""{"tabs":[{"id":"nope"},{"id":5}]}""").Should().BeEmpty();
    }

    [Fact]
    public void Layouts_ShouldReplaceByName_RejectBlankNames_AndRoundTrip()
    {
        var tab = new SentinelTab(Guid.NewGuid(), false);
        var side = Guid.NewGuid();
        var layouts = SentinelTabs.SaveLayout([], new SentinelSavedLayout(" Writing ", [tab], side));
        layouts = SentinelTabs.SaveLayout(layouts, new SentinelSavedLayout("writing", [], null));
        layouts.Should().ContainSingle().Which.Tabs.Should().BeEmpty("the same name, whatever its case, replaces the old layout");
        layouts = SentinelTabs.SaveLayout(layouts, new SentinelSavedLayout("Review", [tab], side));

        FluentActions.Invoking(() => SentinelTabs.SaveLayout(layouts, new SentinelSavedLayout("  ", [], null))).Should().Throw<ArgumentException>();
        var parsed = SentinelTabs.ParseLayouts(SentinelTabs.SerializeLayouts(layouts));
        parsed.Select(layout => layout.Name).Should().Equal("writing", "Review");
        parsed[1].SidePageId.Should().Be(side);
        parsed[1].Tabs.Should().Equal(tab);
    }

    [Fact]
    public void Preferences_ShouldAcceptTheSentinelKeysAsJsonObjects_Only()
    {
        UserPreferenceRules.DefaultFor(UserPreferenceRules.SentinelTabs).Should().Be("{}");
        UserPreferenceRules.IsAllowed(UserPreferenceRules.SentinelSidebar, """{"order":[]}""").Should().BeTrue();
        UserPreferenceRules.IsAllowed(UserPreferenceRules.SentinelLayouts, "[1,2]").Should().BeFalse();
        UserPreferenceRules.IsAllowed(UserPreferenceRules.SentinelTabs, "{\"x\":\"" + new string('a', 17000) + "\"}").Should().BeFalse();
    }
}
