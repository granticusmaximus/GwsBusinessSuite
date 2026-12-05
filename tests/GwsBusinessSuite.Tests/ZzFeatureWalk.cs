using Microsoft.Playwright;
namespace GwsBusinessSuite.Tests;
[Collection("Playwright")]
public sealed class ZzFeatureWalk(PlaywrightBrowserFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Base = "http://localhost:5299";
    private static readonly string Dir = "/private/tmp/claude-501/s/665226619318/scratchpad/walk";
    private void Log(string step, bool ok, string note = "") => output.WriteLine($"WALK {(ok ? "PASS" : "FAIL")} {step} {note}");

    private async Task Step(string name, Func<Task<string>> run)
    {
        try { Log(name, true, await run()); }
        catch (Exception ex) { Log(name, false, ex.GetType().Name + ": " + ex.Message.Split('\n')[0]); }
    }

    [Fact]
    public async Task Walk()
    {
        var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 }, AcceptDownloads = true });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.Console += (_, m) => { if (m.Type == "error") errors.Add(m.Text); };
        await page.GotoAsync($"{Base}/admin/login");
        await page.FillAsync("#gws-login-username", Environment.GetEnvironmentVariable("GWS_AUDIT_USER") ?? "");
        await page.FillAsync("#gws-login-password", Environment.GetEnvironmentVariable("GWS_AUDIT_PASSWORD") ?? "");
        await page.ClickAsync(".gws-login-submit");
        await page.WaitForURLAsync(u => !u.Contains("/admin/login"));
        try { await page.Locator(".gws-density-offer .btn-outline-secondary").ClickAsync(new() { Timeout = 5000 }); } catch { }
        var long90 = new LocatorAssertionsToBeVisibleOptions { Timeout = 90_000 };

        await page.GotoAsync($"{Base}/admin/threat-intel?view=toolbox");
        await Step("CVSS calculator", async () => { await Assertions.Expect(page.GetByText("9.8 Critical")).ToBeVisibleAsync(); return "9.8 Critical shown"; });
        await Step("ATT&CK lookup", async () =>
        {
            await page.GetByLabel("ATT&CK technique ID or name").FillAsync("T1059");
            await page.GetByLabel("ATT&CK technique ID or name").PressAsync("Enter");
            await Assertions.Expect(page.GetByText("Command and Scripting Interpreter").First).ToBeVisibleAsync(long90);
            return "T1059 found";
        });
        await Step("Source health", async () =>
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Check now" }).ClickAsync();
            var line = page.GetByText(" answering · checked");
            await Assertions.Expect(line).ToBeVisibleAsync(long90);
            return await line.InnerTextAsync();
        });
        await Step("Sanctions check", async () =>
        {
            await page.GetByLabel("Organisation or name to check").FillAsync("Rosneft");
            await page.GetByLabel("Organisation or name to check").PressAsync("Enter");
            await Assertions.Expect(page.GetByText("OFAC").First).ToBeVisibleAsync(new() { Timeout = 120_000 });
            return "OFAC match shown";
        });
        await Step("Threat actor lookup", async () =>
        {
            await page.GetByLabel("Threat actor name or alias").FillAsync("APT28");
            await page.GetByLabel("Threat actor name or alias").PressAsync("Enter");
            await Assertions.Expect(page.Locator(".threat-intel-actor summary").Filter(new() { HasText = "APT28" }).First).ToBeVisibleAsync(long90);
            return "APT28 profile";
        });
        await Step("Email analyzer", async () =>
        {
            await page.GetByLabel("Email file to analyze").SetInputFilesAsync(Path.Combine(Dir, "sample.eml"));
            await Assertions.Expect(page.GetByText("Replies go to").First).ToBeVisibleAsync(long90);
            return "warnings shown";
        });
        await Step("File metadata", async () =>
        {
            await page.Locator("#threat-metadata-file").SetInputFilesAsync(Path.Combine(Dir, "pixel.png"));
            await Assertions.Expect(page.Locator(".card", new() { HasText = "File metadata and image analysis" }).GetByText("SHA-256").First).ToBeVisibleAsync(long90);
            return "report with SHA-256";
        });

        await page.GotoAsync($"{Base}/admin/threat-intel?view=signals");
        await Step("Signals sources", async () =>
        {
            await Task.Delay(20_000);
            var counts = new List<string>();
            foreach (var chip in new[] { "Security news", "MISP OSINT (CIRCL)", "Ransomware victim" })
                counts.Add($"{chip}={await page.Locator(".threat-intel-chip", new() { HasText = chip }).Locator(".threat-intel-chip-count").InnerTextAsync()}");
            if (counts.Any(c => c.EndsWith("=0"))) throw new Exception(string.Join(", ", counts));
            return string.Join(", ", counts);
        });

        await page.GotoAsync($"{Base}/admin/threat-intel?view=terminal");
        await Step("Terminal lookups", async () =>
        {
            await page.GetByLabel("Domain or IP to look up").FillAsync("example.com");
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy DNS records" })).ToBeVisibleAsync();
            return $"{await page.Locator("button", new() { HasText = "Copy " }).CountAsync()} command buttons";
        });

        await page.GotoAsync($"{Base}/admin/threat-intel");
        await Step("Investigate + Explain with AI", async () =>
        {
            await page.GetByLabel("Indicator to investigate").FillAsync("8.8.8.8");
            await page.GetByLabel("Indicator to investigate").PressAsync("Enter");
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Explain with AI" })).ToBeVisibleAsync(long90);
            await page.GetByRole(AriaRole.Button, new() { Name = "Explain with AI" }).ClickAsync();
            var reading = page.Locator(".threat-intel-explanation-text");
            await Assertions.Expect(reading).ToBeVisibleAsync(new() { Timeout = 240_000 });
            var text = await reading.InnerTextAsync();
            return text.Replace('\n', ' ')[..Math.Min(140, text.Length)];
        });

        await page.GotoAsync($"{Base}/admin/threat-intel?view=exposure");
        await Step("GitHub footprint", async () =>
        {
            await page.GetByLabel("Email address or username").FillAsync("octocat");
            await page.Locator("#ti-identity-mine").CheckAsync();
            await page.GetByLabel("Email address or username").PressAsync("Enter");
            var row = page.Locator("li, .list-group-item, tr, div").Filter(new() { HasText = "octocat" }).Last;
            await page.GetByRole(AriaRole.Button, new() { Name = "Check", Exact = true }).First.ClickAsync();
            await Assertions.Expect(page.GetByText("Public profile octocat").First).ToBeVisibleAsync(new() { Timeout = 120_000 });
            return "GitHub profile shown";
        });

        // Overwatch: capture Cesium's data sources and imagery as the page adds them.
        await page.AddInitScriptAsync("""
            (function () {
              let c; window.__ds = {}; window.__imgCount = 0;
              Object.defineProperty(window, 'Cesium', { configurable: true, get() { return c; }, set(v) {
                c = v;
                try {
                  const add = v.DataSourceCollection.prototype.add;
                  v.DataSourceCollection.prototype.add = function (ds) { window.__ds[ds.name] = ds; return add.apply(this, arguments); };
                  const addImg = v.ImageryLayerCollection.prototype.addImageryProvider;
                  v.ImageryLayerCollection.prototype.addImageryProvider = function () { window.__imgCount++; return addImg.apply(this, arguments); };
                } catch (e) {}
              }});
            })();
            """);
        await page.GotoAsync($"{Base}/admin/osint");
        await Step("Overwatch loads", async () =>
        {
            await page.Locator(".tg-boot:not(.tg-boot-hidden)").WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 60_000 });
            return (await page.EvaluateAsync<bool>("() => Object.keys(window.__ds).length > 0")) ? "globe up, data sources captured" : throw new Exception("no Cesium data sources captured (native map?)");
        });
        await page.EvaluateAsync("() => window.tacticalGlobe.flyTo('tg-viewport', 51.505, -0.10, 5000, 0.1)");
        await Task.Delay(6000);
        async Task<string> Layer(string toggle, string source, int timeoutSeconds)
        {
            await page.Locator($"[data-tg-toggle=\"{toggle}\"]").ClickAsync();
            for (var i = 0; i < timeoutSeconds; i++)
            {
                var n = await page.EvaluateAsync<int>($"() => window.__ds['{source}'] ? window.__ds['{source}'].entities.values.length : -1");
                if (n > 0) return $"{n} entities";
                await Task.Delay(1000);
            }
            throw new Exception($"{source} still empty after {timeoutSeconds}s");
        }
        await Step("Layer: submarine cables", () => Layer("cables", "tg-cables", 60));
        await Step("Layer: botnet C2", () => Layer("c2", "tg-c2", 60));
        await Step("Layer: mapped CCTV", () => Layer("surveillance", "tg-surveillance", 90));
        await Step("Layer: power & telecom", () => Layer("infrastructure", "tg-infra", 120));
        await Step("Layer: railways", async () =>
        {
            var before = await page.EvaluateAsync<int>("() => window.__imgCount");
            await page.Locator("[data-tg-toggle=\"railways\"]").ClickAsync();
            await Task.Delay(3000);
            var after = await page.EvaluateAsync<int>("() => window.__imgCount");
            return after > before ? "tile layer added" : throw new Exception("no imagery layer added");
        });
        await Step("Layer: case countries toggles", async () => { await page.Locator("[data-tg-toggle=\"case-countries\"]").ClickAsync(); await Task.Delay(3000); return "toggled (no cases, so no pins expected)"; });
        await Step("Layer: historical imagery toggles", async () => { await page.Locator("[data-tg-toggle=\"historical-imagery\"]").ClickAsync(); await Task.Delay(5000); return "toggled"; });
        await Step("Layer glyphs", async () =>
        {
            var glyph = await page.EvaluateAsync<string>("() => getComputedStyle(document.querySelector('[data-tg-toggle=\"infrastructure\"]'), '::before').content");
            return glyph is "none" or "normal" or "" ? throw new Exception("no glyph") : $"glyph {glyph}";
        });
        await page.ScreenshotAsync(new() { Path = Path.Combine(Dir, "overwatch.png") });
        output.WriteLine("WALK console errors: " + string.Join(" | ", errors.Distinct().Take(8)));
        await context.CloseAsync();
    }
}
