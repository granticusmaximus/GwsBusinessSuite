using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed partial class WorldNewsService
{
    private readonly SemaphoreSlim _englishRunning = new(1, 1);
    private readonly OllamaWorkloadScheduler? _workloads;
    private DateTimeOffset _lastEnglishListInvalidation;
    private bool _englishListsDirty;

    internal const int MachineHeadlinesPerPass = 100;

    public string EnglishStatus { get; private set; } = "English translations and report summaries are queued.";

    public async Task<bool> ProcessEnglishAsync(CancellationToken cancellationToken)
    {
        if (!await _englishRunning.WaitAsync(0, cancellationToken)) return false;
        var noWorkDue = false;
        try
        {
            Store.EnsureEnglishQueueIndex();
            var now = DateTimeOffset.UtcNow;
            // Headlines first (05-12-26): 40 short lines a call, biggest stories first, so stories in other
            // languages can be shown in English quickly. Summaries only once no headline is waiting.
            await using var translatorScope = _scopes.CreateAsyncScope();
            var machine = translatorScope.ServiceProvider.GetService<IMachineTranslator>();
            // Machine translation first (LibreTranslate, beside the app since 10-12-26): a fraction of a
            // second a headline, and asked only for the languages it has. Before 10-12-26 the batch was
            // the queue's top 100 whatever the language; the top was always languages it lacked, so it
            // returned nothing and every batch fell to the language model (331 headlines in a day of 27,000).
            var machineLanguages = machine is { IsConfigured: true } ? await machine.LanguagesAsync(cancellationToken) : [];
            if (machineLanguages.Count > 0 && Store.HeadlinesDueEnglish(now, MachineHeadlinesPerPass, machineLanguages) is { Count: > 0 } machineBatch
                && await TranslateByMachineAsync(machine!, machineBatch, cancellationToken) is { } machineSaved)
            {
                EnglishStatus = $"Translated {machineSaved} headlines into English this pass (machine translation).";
                return true;
            }
            // The language model: languages the machine translator doesn't have (or all, while it's down).
            var headlines = Store.HeadlinesDueEnglish(now, HeadlineTranslator.MaxPerCall, machineLanguages, except: true);
            if (headlines.Count > 0)
            {
                EnglishStatus = $"Translating {headlines.Count} headlines into English.";
                Store.DeferEnglishReports(headlines.Select(article => article.Id), now.AddMinutes(10));
                using var headlineTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headlineTimeout.CancelAfter(TimeSpan.FromMinutes(3));
                using var headlineStandAside = _workloads is null ? CancellationTokenSource.CreateLinkedTokenSource(headlineTimeout.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(headlineTimeout.Token, _workloads.InteractiveArrivedToken);
                using var headlineBackground = _workloads?.UseBackgroundPriority();
                using var headlineShared = MacRelayScope.ForSharedWork();
                await using var headlineScope = _scopes.CreateAsyncScope();
                var answer = await headlineScope.ServiceProvider.GetRequiredService<IOllamaService>().GenerateAsync(
                    _model, HeadlineTranslator.SystemPrompt, HeadlineTranslator.Prompt(headlines), 4_096, headlineStandAside.Token);
                var english = HeadlineTranslator.Parse(answer, headlines);
                var savedHeadlines = Store.SaveEnglishHeadlines(english, headlines, DateTimeOffset.UtcNow);
                if (english.Count < headlines.Count)
                    _logger.LogInformation("World News headline pass returned {Returned} of {Expected}; the rest retry in 10 minutes",
                        english.Count, headlines.Count);
                EnglishStatus = $"Translated {savedHeadlines} headlines into English this pass.";
                if (savedHeadlines > 0) _englishListsDirty = true;
                return savedHeadlines > 0;
            }
            // Reserve part of every pass for old reports so a busy feed cannot starve the archive.
            var pending = Store.ReportsDueEnglish(now, HeadlineTranslator.ReportsPerCall - 2)
                .Concat(Store.ReportsDueEnglish(now, 2, oldestFirst: true))
                .DistinctBy(article => article.Id).ToList();
            if (pending.Count == 0)
            {
                noWorkDue = true;
                EnglishStatus = "Waiting for incoming reports or scheduled English retries.";
                return false;
            }
            EnglishStatus = $"Preparing English headlines, descriptions and summaries for {pending.Count} reports.";
            Store.DeferEnglishReports(pending.Select(article => article.Id), now.AddMinutes(15));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var standAside = _workloads is null ? CancellationTokenSource.CreateLinkedTokenSource(timeout.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _workloads.InteractiveArrivedToken);
            // Per-report summaries are optional AI work (06-12-26, one AI budget): only while the AI is free.
            using var background = _workloads?.UseOptionalPriority();
            using var shared = MacRelayScope.ForSharedWork();
            await using var scope = _scopes.CreateAsyncScope();
            var raw = await scope.ServiceProvider.GetRequiredService<IOllamaService>().GenerateAsync(
                _model, HeadlineTranslator.ReportSystemPrompt, HeadlineTranslator.ReportPrompt(pending), 16_384, standAside.Token);
            var translations = HeadlineTranslator.ParseReports(raw, pending);
            var saved = Store.SaveEnglishReports(translations, DateTimeOffset.UtcNow);
            if (translations.Count != pending.Count)
                _logger.LogWarning("World News English pass returned {Returned} of {Expected} reports; missing reports will retry",
                    translations.Count, pending.Count);
            if (saved != translations.Count)
                _logger.LogInformation("World News English pass discarded {Count} removed or changed reports", translations.Count - saved);
            EnglishStatus = $"Prepared {saved} English reports this pass; incoming news and archive processing continue." +
                (translations.Count < pending.Count ? " Missing results are scheduled for retry." : "");
            if (saved > 0) _englishListsDirty = true;
            return saved > 0;
        }
        catch (ServerAiUnavailableException)
        {
            EnglishStatus = "English processing is waiting for the configured AI service or an available admin Mac.";
            return false;
        }
        catch (AiBusyException)
        {
            EnglishStatus = "Report summaries wait while the AI does more important work; headlines keep being translated.";
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            EnglishStatus = "English processing paused for interactive AI work or a timeout; reports will retry.";
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or SqliteException)
        {
            EnglishStatus = "English processing failed; reports remain pending and will retry automatically.";
            // A dropped connection to the AI machine (the Mac going to sleep, a failover) is routine and
            // retried; only other failures are warnings (20-11-26: 109 warnings a day, all retried).
            if (ex is HttpRequestException { StatusCode: null })
                _logger.LogInformation(ex, "World News English report processing paused: the AI machine dropped the connection; the backlog will retry");
            else
                _logger.LogWarning(ex, "World News English report processing failed; the backlog will retry");
            return false;
        }
        finally
        {
            if (_englishListsDirty &&
                (noWorkDue || DateTimeOffset.UtcNow - _lastEnglishListInvalidation >= TimeSpan.FromMinutes(1)))
            {
                ClearLists(rebuild: false);
                _mapCache?.Clear();
                _lastEnglishListInvalidation = DateTimeOffset.UtcNow;
                _englishListsDirty = false;
            }
            _englishRunning.Release();
            Changed?.Invoke();
        }
    }

    // One machine pass over these reports: saves what came back. Ids it gave nothing for (unchanged
    // text, an empty answer) wait 6 hours so they can't hold the front of the queue. Null when the
    // translator can't be reached.
    private async Task<int?> TranslateByMachineAsync(IMachineTranslator machine, IReadOnlyList<WorldArticle> batch, CancellationToken cancellationToken)
    {
        var english = await machine.ToEnglishAsync(batch.Select(a => new MachineTranslationItem(a.Id, a.Language, a.Title)).ToList(), cancellationToken);
        if (english is null) return null;
        var saved = Store.SaveEnglishHeadlines(english, batch, DateTimeOffset.UtcNow);
        var missed = batch.Where(article => !english.ContainsKey(article.Id)).Select(article => article.Id).ToList();
        if (missed.Count > 0) Store.DeferEnglishReports(missed, DateTimeOffset.UtcNow.AddHours(6));
        if (saved > 0) _englishListsDirty = true;
        return saved;
    }

    // A story someone opens (10-12-26, Grant: no "English translation pending"): its reports' headlines
    // are translated there and then, ahead of the queue, by machine translation. True when any were.
    public async Task<bool> TranslateStoryNowAsync(string eventId, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IMachineTranslator>() is not { IsConfigured: true } machine) return false;
        try
        {
            var languages = await machine.LanguagesAsync(cancellationToken);
            if (languages.Count == 0) return false;
            var due = await Task.Run(() => Store.HeadlinesDueEnglish(DateTimeOffset.UtcNow, 80, languages, eventIds: [eventId]), cancellationToken);
            if (due.Count == 0) return false;
            var saved = await TranslateByMachineAsync(machine, due, cancellationToken);
            if (saved > 0) Changed?.Invoke();
            return saved > 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or SqliteException)
        {
            _logger.LogInformation(ex, "Translating story {EventId} on opening failed; the queue will do it", eventId);
            return false;
        }
    }
}
