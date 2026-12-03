using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// F-001 / F-281 (03-12-26): the workspace switcher heads Sentinel's sidebar toolbar, whose compact
// icon-button rule (1.85rem square, no border) mustn't squash the switcher's dialog buttons. With
// the real app.css on a phone and a desktop.
[Collection("Playwright")]
public sealed class SentinelWorkspaceSwitcherBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static string AppCss => string.Concat(new[] { "app.css", "css/gws-responsive.css" }.Select(file =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot", file)))));

    // The toolbar as Wiki.razor draws it, with SentinelWorkspaceSwitcher's markup and its members dialog open.
    private const string Markup = """
        <main class="gws-content"><div class="sentinel-workspace">
          <aside class="sentinel-local-sidebar is-mobile-open" style="width:254px;height:600px">
            <div class="sentinel-nav-panel">
              <div class="sentinel-nav-toolbar">
                <div class="sentinel-workspace-switcher">
                  <div class="dropdown">
                    <button type="button" class="sentinel-workspace-current dropdown-toggle" aria-label="Workspace: A workspace with quite a long name. Switch workspace">
                      <span class="sentinel-workspace-icon">🚀</span>
                      <span class="sentinel-workspace-text"><span class="fw-semibold text-truncate">A workspace with quite a long name</span><small>3 members</small></span>
                    </button>
                  </div>
                </div>
                <div class="modal d-block sentinel-workspace-modal" role="dialog" aria-modal="true">
                  <div class="modal-dialog modal-dialog-centered"><div class="modal-content">
                    <div class="modal-header"><h2 class="modal-title h5">Launch team</h2><button type="button" class="btn-close" aria-label="Close"></button></div>
                    <div class="modal-body"><form class="input-group"><input class="form-control" placeholder="Username" />
                      <button type="submit" class="btn btn-primary" id="add">Add member</button></form></div>
                    <div class="modal-footer"><button type="button" class="btn btn-outline-danger me-auto" id="delete">Delete workspace</button>
                      <button type="button" class="btn btn-outline-secondary" id="close">Close</button></div>
                  </div></div>
                </div>
                <div class="d-flex gap-1"><button class="btn btn-sm btn-outline-secondary" id="newpage" title="New blank page">+</button></div>
              </div>
            </div>
          </aside>
        </div></main>
        """;

    [Theory]
    [InlineData(390, 844, true)]
    [InlineData(1440, 900, false)]
    public async Task TheSwitcherShouldFitTheSidebar_AndItsDialogButtonsKeepTheirSize(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height }, HasTouch = phone, IsMobile = phone
        });
        var page = await context.NewPageAsync();
        await page.SetContentAsync($"<html><head><meta name='viewport' content='width=device-width, initial-scale=1'></head><body>{Markup}</body></html>");
        await page.AddStyleTagAsync(new() { Content = AppCss });

        var sidebar = (await page.Locator(".sentinel-local-sidebar").BoundingBoxAsync())!;
        var switcher = (await page.Locator(".sentinel-workspace-current").BoundingBoxAsync())!;
        (switcher.X + switcher.Width).Should().BeLessThanOrEqualTo(sidebar.X + sidebar.Width + 0.5f, "a long name truncates inside the sidebar");
        switcher.Height.Should().BeGreaterThanOrEqualTo(phone ? 40 : 32);

        foreach (var id in new[] { "add", "delete", "close" })
        {
            var box = (await page.Locator($"#{id}").BoundingBoxAsync())!;
            box.Width.Should().BeGreaterThan(50, $"#{id} keeps its label width, not the toolbar's 1.85rem square");
            box.Height.Should().BeGreaterThanOrEqualTo(34);
        }
        var dialog = (await page.Locator(".sentinel-workspace-modal .modal-content").BoundingBoxAsync())!;
        dialog.Width.Should().BeLessThanOrEqualTo(width, "the dialog fits the screen");
        (await page.Locator("#newpage").BoundingBoxAsync())!.Width.Should().BeLessThanOrEqualTo(44, "the toolbar's own icon buttons stay compact (44px touch targets on a phone)");

        await page.Locator(".sentinel-workspace-current").FocusAsync();
        (await page.EvaluateAsync<string>("getComputedStyle(document.activeElement).outlineStyle")).Should().Be("solid", "visible keyboard focus");
    }
}
