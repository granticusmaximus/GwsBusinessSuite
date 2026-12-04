using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-311 form cover/icon and F-323 file questions (03-12-26).
public sealed class SentinelPublicFormExtrasTests
{
    [Fact]
    public void FileQuestions_ShouldTakeOnlyStoredUploads_OfAllowedKinds()
    {
        var title = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Name", Type = WikiDatabasePropertyTypes.Title, ConfigJson = "{}" };
        var cv = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "CV", Type = WikiDatabasePropertyTypes.Files, ConfigJson = "{}", SortOrder = 1 };
        var database = new WikiDatabase { Title = "Applications", CreatedBy = "grant", Properties = [title, cv] };
        var settings = new WikiDatabaseFormSettings();
        SentinelPublicForm.Questions(database, settings).Should().Contain(cv);

        var stored = WikiFileValues.Format(Guid.NewGuid(), "cv.pdf");
        var (values, errors) = SentinelPublicForm.BuildRow(database, settings, new Dictionary<string, IReadOnlyList<string>>
        {
            [title.Id.ToString()] = ["Ann"],
            [cv.Id.ToString()] = [stored, "https://evil.example/x"]
        });
        errors.Should().BeEmpty();
        WikiPropertyValues.GetMultiSelect(values, cv.Id).Should().Equal(stored);

        SentinelPublicForm.IsAllowedUpload("cv.pdf", 1000).Should().BeTrue();
        SentinelPublicForm.IsAllowedUpload("page.html", 1000).Should().BeFalse();
        SentinelPublicForm.IsAllowedUpload("logo.svg", 1000).Should().BeFalse();
        SentinelPublicForm.IsAllowedUpload("big.pdf", SentinelPublicForm.MaxUploadBytes + 1).Should().BeFalse();
        SentinelPublicForm.IsAllowedUpload("empty.pdf", 0).Should().BeFalse();
    }

    [Fact]
    public void CoverAndIcon_ShouldRoundTripInTheViewConfig()
    {
        var config = WikiDatabaseViewConfig.Empty with { FormSettings = new WikiDatabaseFormSettings("Apply", CoverImageUrl: "https://example.com/c.jpg", Icon: "📝") };
        var back = WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(config)).FormSettings!;
        back.CoverImageUrl.Should().Be("https://example.com/c.jpg");
        back.Icon.Should().Be("📝");
    }
}
