using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// Dragging a card (12-12-26, Grant): the floating copy showed a list bullet and trailed the pointer
// at the start of a drag. The real kanban-board.js and Board.razor.css run against a two-column board.
[Collection("Playwright")]
public sealed class KanbanDragBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));

    private const string Shell = """
        <!doctype html><html><head><base href="/" />
        <link rel="stylesheet" href="/board.css" />
        <style>*, ::before, ::after { box-sizing: border-box; } body { margin: 0; font: 14px sans-serif; } .kb-columns { display: flex; gap: 16px; padding: 40px; } .kb-column { width: 260px; min-height: 300px; }</style>
        </head><body>
        <div class="kb" id="board">
          <div class="kb-columns" data-kb-scroller>
            <section class="kb-column" data-kb-column="todo"><ol class="kb-cards" data-kb-cards>
              <li class="kb-card" data-kb-card="a" tabindex="0" id="card">First card</li>
              <li class="kb-card" data-kb-card="b" tabindex="0">Second card</li>
            </ol></section>
            <section class="kb-column" data-kb-column="done"><ol class="kb-cards" data-kb-cards></ol></section>
          </div>
        </div>
        <script type="module">
          import { init } from '/js/kanban-board.js';
          const dotnet = { invokeMethodAsync: () => Promise.resolve(false) };
          init(document.getElementById('board'), dotnet);
          window.__ready = true;
        </script>
        </body></html>
        """;

    [Fact]
    public async Task DraggedCopy_ShouldShowNoListMarker_AndFollowThePointerWithoutEasing()
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1280, Height = 800 } });
        await page.RouteAsync("http://localhost/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            var (type, body) = path switch
            {
                "js/kanban-board.js" => ("application/javascript", await File.ReadAllTextAsync(Path.Combine(Root, "wwwroot/js/kanban-board.js"))),
                "board.css" => ("text/css", await File.ReadAllTextAsync(Path.Combine(Root, "Components/Pages/BusinessSuite/Board.razor.css"))),
                _ => ("text/html", Shell)
            };
            await route.FulfillAsync(new() { Status = 200, ContentType = type, Body = body });
        });
        await page.GotoAsync("http://localhost/admin/boards/x");
        await page.WaitForFunctionAsync("() => window.__ready === true");

        var card = (await page.Locator("#card").BoundingBoxAsync())!;
        var (x, y) = (card.X + 20, card.Y + card.Height / 2);
        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x + 150, y + 40, new() { Steps = 3 });

        var ghost = page.Locator(".kb-ghost");
        (await ghost.CountAsync()).Should().Be(1);
        (await ghost.EvaluateAsync<string>("g => getComputedStyle(g).listStyleType")).Should().Be("none");
        (await ghost.EvaluateAsync<string>("g => getComputedStyle(g).transitionDuration")).Should().Be("0s");
        // Where the copy is drawn right now, no animation frame later: under the pointer, held where it
        // was pressed (its centre, since it leans into the move).
        var drawn = (await ghost.BoundingBoxAsync())!;
        (drawn.X + drawn.Width / 2).Should().BeApproximately(card.X + card.Width / 2 + 150, 6);
        (drawn.Y + drawn.Height / 2).Should().BeApproximately(card.Y + card.Height / 2 + 40, 6);

        await page.Mouse.UpAsync();
        (await page.Locator(".kb-ghost").CountAsync()).Should().Be(0);
        await page.CloseAsync();
    }
}
