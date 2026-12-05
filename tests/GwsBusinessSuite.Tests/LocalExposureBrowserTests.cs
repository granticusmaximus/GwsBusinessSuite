using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace GwsBusinessSuite.Tests;

[Collection("Playwright")]
public sealed class LocalExposureBrowserTests(PlaywrightBrowserFixture fixture)
{
    [Fact]
    public async Task LocalDataset_CountsExactIdentifiersWithoutSubmittingARequest()
    {
        var scriptPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/wwwroot/js/local-exposure-check.js"));
        var script = await File.ReadAllTextAsync(scriptPath);
        await using var page = await fixture.Browser.NewPageAsync();
        var requests = new List<string>();
        await page.RouteAsync("http://localhost/**", route =>
        {
            requests.Add(route.Request.Method + " " + new Uri(route.Request.Url).PathAndQuery);
            return new Uri(route.Request.Url).AbsolutePath == "/check.js"
                ? route.FulfillAsync(new() { Body = script, ContentType = "application/javascript" })
                : route.FulfillAsync(new() { ContentType = "text/html", Body = """
                    <form><fieldset disabled>
                      <input type="file" name="dataset">
                      <input name="email"><input name="username"><input name="phone">
                      <input type="checkbox" name="confirmed">
                      <button type="submit">Check file</button>
                    </fieldset><p data-result></p></form>
                    <script type="module">
                        import { attach } from '/check.js';
                        attach(document.querySelector('form'));
                    </script>
                    """ });
        });
        await page.GotoAsync("http://localhost/");
        await page.Locator("[name=dataset]").SetInputFilesAsync(new FilePayload
        {
            Name = "fixture.csv", MimeType = "text/csv",
            Buffer = System.Text.Encoding.UTF8.GetBytes("ALICE@example.test,@alice,+1 (202) 555-0147\nalice@example.test.invalid,malice,+120255501479\n")
        });
        await page.Locator("[name=email]").FillAsync("alice@example.test");
        await page.Locator("[name=username]").FillAsync("alice");
        await page.Locator("[name=phone]").FillAsync("+12025550147");
        await page.Locator("[name=confirmed]").CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Check file" }).ClickAsync();
        await Expect(page.Locator("[data-result]")).ToHaveTextAsync("email: 1 matching occurrences · username: 1 matching occurrences · phone: 1 matching occurrences");
        Assert.All(requests, request => Assert.Contains(request, new[] { "GET /", "GET /check.js", "GET /favicon.ico" }));
    }
}
