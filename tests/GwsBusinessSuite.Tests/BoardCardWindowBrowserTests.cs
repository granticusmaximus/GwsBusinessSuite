using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// Board card windows (28-11-26, Grant): a card opens in a wide window moved by its header, several at
// once, with Esc closing the window it's pressed in, else the front one. The real app.js (the drag)
// and kanban-board.js (the keys) run against a copy of the windows' markup.
[Collection("Playwright")]
public sealed class BoardCardWindowBrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string WwwRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    private const string Shell = """
        <!doctype html><html><head><base href="/" />
        <style>
          body { margin: 0; font: 14px sans-serif; }
          [data-gws-window] { position: fixed; width: 400px; height: 300px; background: #fff; border: 1px solid #999; }
          [data-gws-window-handle] { height: 40px; background: #ddd; }
          #w1 { left: 100px; top: 80px; z-index: 1060; }
          #w2 { left: 140px; top: 120px; z-index: 1061; }
        </style>
        </head><body>
        <div class="kb" id="board"><ul><li data-kb-card tabindex="0" id="card">A card</li></ul></div>
        <div class="sentinel-row-page-host sentinel-row-page-window" data-gws-window id="w1" tabindex="-1">
          <header data-gws-window-handle><span id="w1-title">First</span><button type="button" data-gws-window-close data-for="w1">x</button></header>
          <input id="w1-field" />
        </div>
        <div class="sentinel-row-page-host sentinel-row-page-window is-front" data-gws-window id="w2" tabindex="-1">
          <header data-gws-window-handle><span>Second</span><button type="button" data-gws-window-close data-for="w2">x</button></header>
          <div id="w2-editor" contenteditable="true">Text</div>
        </div>
        <script>
          window.__closed = [];
          document.addEventListener('click', e => {
            const button = e.target.closest('[data-gws-window-close]');
            if (!button) return;
            const id = button.getAttribute('data-for');
            window.__closed.push(id);
            document.getElementById(id).remove();
            const left = document.querySelector('[data-gws-window]');
            if (left) left.classList.add('is-front');
          });
          // The page editor closes its own menu on Esc and says so (preventDefault).
          document.getElementById('w2-editor').addEventListener('keydown', e => { if (e.key === 'Escape' && window.__menuOpen) { e.preventDefault(); window.__menuOpen = false; } });
        </script>
        <script src="/app.js"></script>
        <script type="module">
          import { init } from '/js/kanban-board.js';
          window.__calls = [];
          const dotnet = { invokeMethodAsync: (name, ...args) => { window.__calls.push(name); return Promise.resolve(false); } };
          init(document.getElementById('board'), dotnet);
          window.__ready = true;
        </script>
        </body></html>
        """;

    private async Task<IPage> OpenAsync(string? draggable = null)
    {
        var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1280, Height = 800 } });
        await page.RouteAsync("http://localhost/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            if (path is "app.js" or "js/kanban-board.js")
            {
                await route.FulfillAsync(new() { Status = 200, ContentType = "application/javascript", Body = await File.ReadAllTextAsync(Path.Combine(WwwRoot, path)) });
                return;
            }
            var shell = draggable is null ? Shell : Shell.Replace("#w2 { left: 140px;", $"#w2 {{ --gws-window-draggable: {draggable}; left: 140px;", StringComparison.Ordinal);
            await route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = shell });
        });
        await page.GotoAsync("http://localhost/admin/boards/x");
        await page.WaitForFunctionAsync("() => window.__ready === true");
        return page;
    }

    private static async Task DragHeaderAsync(IPage page, string window, int dx, int dy)
    {
        var header = (await page.Locator($"#{window} [data-gws-window-handle] span").BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(header.X + 5, header.Y + 5);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(header.X + 5 + dx, header.Y + 5 + dy, new() { Steps = 6 });
        await page.Mouse.UpAsync();
    }

    private static Task<double[]> PositionAsync(IPage page, string window) =>
        page.EvaluateAsync<double[]>($"() => {{ const r = document.getElementById('{window}').getBoundingClientRect(); return [r.left, r.top]; }}");

    private static Task<string[]> ClosedAsync(IPage page) => page.EvaluateAsync<string[]>("() => window.__closed");

    [Fact]
    public async Task Window_ShouldMoveByItsHeader_AndStayPutWhereItsCssSaysItCannot()
    {
        await using var page = await OpenAsync();
        await DragHeaderAsync(page, "w2", -60, 90);
        (await PositionAsync(page, "w2")).Should().Equal([80, 210], "the window follows the header");
        (await PositionAsync(page, "w1")).Should().Equal([100, 80], "only the dragged window moves");

        await using var phone = await OpenAsync(draggable: "0");
        await DragHeaderAsync(phone, "w2", -60, 90);
        (await PositionAsync(phone, "w2")).Should().Equal([140, 120], "a window filling a phone doesn't drag");
    }

    [Fact]
    public async Task Escape_ShouldCloseTheWindowItsPressedIn_ElseTheFrontOne_AndLeaveTheEditorsOwnEscape()
    {
        await using var page = await OpenAsync();

        // In the back window (typing in its field): that window closes, not the front one.
        await page.FocusAsync("#w1-field");
        await page.Keyboard.PressAsync("Escape");
        (await ClosedAsync(page)).Should().Equal("w1");

        // The editor used Esc to close its menu: the window stays.
        await page.EvaluateAsync("() => { window.__menuOpen = true; }");
        await page.FocusAsync("#w2-editor");
        await page.Keyboard.PressAsync("Escape");
        (await ClosedAsync(page)).Should().Equal("w1");

        // On the board, with a window open: the front window closes, and the board doesn't also act on it.
        await page.FocusAsync("#card");
        await page.Keyboard.PressAsync("Escape");
        (await ClosedAsync(page)).Should().Equal("w1", "w2");
        (await page.EvaluateAsync<string[]>("() => window.__calls")).Should().NotContain("ClearSelection");

        // No windows left: Esc is the board's again (clear the selection).
        await page.Keyboard.PressAsync("Escape");
        (await page.EvaluateAsync<string[]>("() => window.__calls")).Should().Contain("ClearSelection");
    }
}
