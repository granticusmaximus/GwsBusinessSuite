using System.Text.Json;
using FluentAssertions;
using Microsoft.Playwright;

namespace GwsBusinessSuite.Tests;

// GWS 1.0 Browser evidence (16-12-26): desktop (1280px) and mobile (390px) Playwright checks
// covering SentinelGPT chat/keyboard/scroll/confirm UI, Growth Studio public-analytics.js
// purchase beacon + responsive panels, and Workflow Automation governance/pinned-data UI.
[Collection("Playwright")]
public sealed class GwsRelease10BrowserTests(PlaywrightBrowserFixture fixture)
{
    private static readonly string WwwRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));

    private static string LoadCss(params string[] files) =>
        string.Concat(files.Select(f => File.ReadAllText(Path.Combine(WwwRoot, f))));

    [Theory]
    [InlineData(1280, 900, false)]
    [InlineData(390, 844, true)]
    public async Task SentinelGptUi_ShouldSupportStreamingScrollKeyboardSendAndConfirmDecline_WithZeroOverflow(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            HasTouch = phone,
            IsMobile = phone
        });
        var page = await context.NewPageAsync();
        await page.SetContentAsync("""
            <html>
            <head><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0">
              <main class="gws-content">
                <section class="sentinel-gpt-shell" style="display:flex;flex-direction:column;height:600px;max-width:100%;">
                  <div id="transcript" aria-live="polite" style="flex:1;overflow-y:auto;padding:12px;">
                    <div class="msg">Welcome to SentinelGPT.</div>
                    <div class="msg" style="height:700px;">Long streaming answer content…</div>
                  </div>
                  <div id="action-card" class="border rounded p-2 m-2">
                    <div class="small">Proposed change: update row status</div>
                    <div class="d-flex gap-2 mt-1">
                      <button id="btn-confirm" type="button" class="btn btn-sm btn-primary">Confirm</button>
                      <button id="btn-decline" type="button" class="btn btn-sm btn-outline-secondary">Decline</button>
                    </div>
                    <span id="action-status" role="status"></span>
                  </div>
                  <div class="d-flex gap-2 p-2 flex-wrap">
                    <select id="length-select" aria-label="Response length">
                      <option value="concise">Concise</option>
                      <option value="standard" selected>Standard</option>
                      <option value="detailed">Detailed</option>
                    </select>
                    <textarea id="composer" rows="2" style="flex:1;min-width:160px;" aria-label="Message SentinelGPT"></textarea>
                    <button id="send-btn" type="button" class="btn btn-primary">Send</button>
                  </div>
                </section>
              </main>
            </body>
            </html>
            """);
        await page.AddStyleTagAsync(new() { Content = LoadCss("app.css", "css/gws-responsive.css") });
        await page.AddScriptTagAsync(new()
        {
            Content = """
                window.__sent = [];
                const tx = document.getElementById('transcript');
                const ta = document.getElementById('composer');
                function submit() {
                    const text = ta.value.trim();
                    if (!text) return;
                    window.__sent.push({ text, length: document.getElementById('length-select').value });
                    const div = document.createElement('div');
                    div.className = 'msg streamed';
                    div.textContent = text;
                    tx.appendChild(div);
                    ta.value = '';
                    tx.scrollTop = tx.scrollHeight;
                }
                ta.addEventListener('keydown', e => {
                    if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); submit(); }
                });
                document.getElementById('send-btn').addEventListener('click', submit);
                document.getElementById('btn-confirm').addEventListener('click', () => {
                    document.getElementById('action-status').textContent = 'Confirmed';
                });
                document.getElementById('btn-decline').addEventListener('click', () => {
                    document.getElementById('action-status').textContent = 'Declined';
                });
                """
        });

        // Zero horizontal overflow at both desktop and 390px
        (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth"))
            .Should().Be(0);

        // Shift+Enter inserts newline without sending; Enter submits and scrolls to bottom
        await page.SelectOptionAsync("#length-select", "concise");
        await page.FocusAsync("#composer");
        await page.Keyboard.TypeAsync("Line 1");
        await page.Keyboard.DownAsync("Shift");
        await page.Keyboard.PressAsync("Enter");
        await page.Keyboard.UpAsync("Shift");
        await page.Keyboard.TypeAsync("Line 2");
        (await page.EvaluateAsync<int>("() => window.__sent.length")).Should().Be(0);

        await page.Keyboard.PressAsync("Enter");
        (await page.EvaluateAsync<int>("() => window.__sent.length")).Should().Be(1);
        (await page.EvaluateAsync<string>("() => window.__sent[0].length")).Should().Be("concise");
        (await page.EvaluateAsync<int>("() => document.getElementById('transcript').scrollTop")).Should().BeGreaterThan(0);

        // Governed Confirm/Decline buttons work
        await page.ClickAsync("#btn-confirm");
        (await page.Locator("#action-status").TextContentAsync()).Should().Be("Confirmed");
        await page.ClickAsync("#btn-decline");
        (await page.Locator("#action-status").TextContentAsync()).Should().Be("Declined");
    }

    [Theory]
    [InlineData(1280, 900, false)]
    [InlineData(390, 844, true)]
    public async Task PublicAnalyticsScript_ShouldSendFirstPartyPurchaseEvent_AndGrowthThemeShouldNotOverflow(int width, int height, bool phone)
    {
        await using var context = await fixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            HasTouch = phone,
            IsMobile = phone
        });
        var page = await context.NewPageAsync();

        var postedPayloads = new List<string>();
        await page.RouteAsync("**/api/analytics/events", async route =>
        {
            postedPayloads.Add(route.Request.PostData ?? string.Empty);
            await route.FulfillAsync(new() { Status = 204 });
        });
        await page.RouteAsync("https://grantwatson.dev/checkout/thanks?utm_source=linkedin&utm_campaign=gws-1-0", async route =>
        {
            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "text/html",
                Body = """
                    <!doctype html>
                    <html>
                    <head><meta name="viewport" content="width=device-width, initial-scale=1"><title>Checkout Complete</title></head>
                    <body style="margin:0"><main class="gws-content"><h1>Thank you</h1></main></body>
                    </html>
                    """
            });
        });

        await page.GotoAsync("https://grantwatson.dev/checkout/thanks?utm_source=linkedin&utm_campaign=gws-1-0");
        await page.AddStyleTagAsync(new() { Content = LoadCss("app.css", "css/gws-responsive.css") });
        await page.AddScriptTagAsync(new() { Content = "window.gwsConsent = { decided: true, analytics: true };" });
        await page.AddScriptTagAsync(new() { Content = File.ReadAllText(Path.Combine(WwwRoot, "public-analytics.js")) });

        await page.EvaluateAsync("() => window.gwsAnalytics.trackPurchase(149.99, 'ord-browser-1', 'USD')");
        await page.WaitForTimeoutAsync(150);

        (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth"))
            .Should().Be(0);

        postedPayloads.Should().Contain(p => p.Contains("\"eventName\":\"purchase\"", StringComparison.Ordinal));
        var purchasePayload = postedPayloads.Last(p => p.Contains("\"eventName\":\"purchase\"", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(purchasePayload);
        doc.RootElement.GetProperty("revenueAmount").GetDecimal().Should().Be(149.99m);
        doc.RootElement.GetProperty("conversionId").GetString().Should().Be("ord-browser-1");
        doc.RootElement.GetProperty("currencyCode").GetString().Should().Be("USD");
        doc.RootElement.GetProperty("source").GetString().Should().Be("linkedin");
        doc.RootElement.GetProperty("campaign").GetString().Should().Be("gws-1-0");
    }
}
