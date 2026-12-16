using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Automation;

public sealed partial class AutomationNodeRegistry
{
    private async Task<AutomationNodeRunResult> ExecuteCjListOffersAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        if (dbContextFactory is null)
            throw new InvalidOperationException("Database access is not available to the automation engine.");

        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var query = ResolveText(parameters["query"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();
        var network = ResolveText(parameters["network"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();
        var limit = Math.Clamp(parameters["limit"]?.GetValue<int>() ?? 20, 1, 100);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var offersQuery = db.AffiliateOffers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(network))
            offersQuery = offersQuery.Where(o => o.Network == network);
        var offers = await offersQuery.OrderBy(o => o.AdvertiserName).ThenBy(o => o.Id).Take(250).ToListAsync(cancellationToken);
        if (!string.IsNullOrEmpty(query))
        {
            offers = offers.Where(o =>
                o.AdvertiserName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || o.LinkName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (o.Category ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var selected = offers.Take(limit).Select(o => new JsonObject
        {
            ["id"] = o.Id.ToString(),
            ["network"] = o.Network,
            ["advertiserId"] = o.AdvertiserId,
            ["advertiserName"] = o.AdvertiserName,
            ["linkName"] = o.LinkName,
            ["category"] = o.Category ?? string.Empty,
            ["trackingUrl"] = o.TrackingUrl ?? string.Empty
        });

        var output = source.DeepClone().AsObject();
        var array = new JsonArray();
        foreach (var item in selected) array.Add(item);
        output["cjOffers"] = array;
        output["cjOfferCount"] = array.Count;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteCjCreatePlacementAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        if (dbContextFactory is null)
            throw new InvalidOperationException("Database access is not available to the automation engine.");

        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var articleId = ParseRequiredGuid(ResolveText(parameters["articleId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName), node.Name, "articleId");
        var offerId = ParseRequiredGuid(ResolveText(parameters["offerId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName), node.Name, "offerId");
        var slotToken = ResolveText(parameters["slotToken"]?.GetValue<string>() ?? "inline-1", input, nodeOutputsByName).Trim();
        var cta = ResolveText(parameters["callToActionText"]?.GetValue<string>() ?? "Explore Offer", input, nodeOutputsByName).Trim();

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var articleExists = await db.Articles.AsNoTracking().AnyAsync(a => a.Id == articleId, cancellationToken);
        if (!articleExists) throw new InvalidOperationException($"{node.Name}: article {articleId} was not found.");
        var offer = await db.AffiliateOffers.AsNoTracking().OrderBy(o => o.Id).FirstOrDefaultAsync(o => o.Id == offerId, cancellationToken)
            ?? throw new InvalidOperationException($"{node.Name}: CJ offer {offerId} was not found.");

        var placement = new ArticleAffiliatePlacement
        {
            ArticleId = articleId,
            SlotToken = string.IsNullOrWhiteSpace(slotToken) ? "inline-1" : slotToken,
            AdvertiserId = offer.AdvertiserId,
            AdvertiserName = offer.AdvertiserName,
            LinkName = offer.LinkName,
            Category = offer.Category ?? string.Empty,
            TrackingUrl = offer.TrackingUrl ?? string.Empty,
            ImageUrl = offer.ImageUrl,
            CallToActionText = string.IsNullOrWhiteSpace(cta) ? "Explore Offer" : cta,
            SortOrder = await db.ArticleAffiliatePlacements.CountAsync(p => p.ArticleId == articleId, cancellationToken)
        };
        await db.ArticleAffiliatePlacements.AddAsync(placement, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var output = source.DeepClone().AsObject();
        output["cjPlacement"] = new JsonObject
        {
            ["placementId"] = placement.Id.ToString(),
            ["articleId"] = articleId.ToString(),
            ["offerId"] = offerId.ToString(),
            ["slotToken"] = placement.SlotToken
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteStorageListMediaAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var media = serviceProvider?.GetService(typeof(IMediaLibraryService)) as IMediaLibraryService
            ?? throw new InvalidOperationException("Media library storage is not available to the automation engine.");

        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var query = ResolveText(parameters["query"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();
        var limit = Math.Clamp(parameters["limit"]?.GetValue<int>() ?? 20, 1, 100);

        var items = await media.ListAsync(cancellationToken);
        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(i =>
                i.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.AltText.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var array = new JsonArray();
        foreach (var item in items.Take(limit))
        {
            array.Add(new JsonObject
            {
                ["id"] = item.Id.ToString(),
                ["fileName"] = item.FileName,
                ["contentType"] = item.ContentType,
                ["sizeBytes"] = item.SizeBytes,
                ["url"] = $"/media/{item.Id}"
            });
        }

        var output = source.DeepClone().AsObject();
        output["media"] = array;
        output["mediaCount"] = array.Count;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteStorageSaveMediaAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var media = serviceProvider?.GetService(typeof(IMediaLibraryService)) as IMediaLibraryService
            ?? throw new InvalidOperationException("Media library storage is not available to the automation engine.");

        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var fileName = ResolveText(parameters["fileName"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();
        var base64 = ResolveText(parameters["contentBase64"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();
        var altText = ResolveText(parameters["altText"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName).Trim();

        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(base64))
            throw new InvalidOperationException($"{node.Name} requires fileName and contentBase64.");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException ex) { throw new InvalidOperationException($"{node.Name}: contentBase64 is not valid base64: {ex.Message}"); }

        var saved = await media.UploadAsync(fileName, bytes, altText, cancellationToken);
        var output = source.DeepClone().AsObject();
        output["savedMedia"] = new JsonObject
        {
            ["id"] = saved.Id.ToString(),
            ["fileName"] = saved.FileName,
            ["contentType"] = saved.ContentType,
            ["sizeBytes"] = saved.SizeBytes,
            ["url"] = $"/media/{saved.Id}"
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }
}
