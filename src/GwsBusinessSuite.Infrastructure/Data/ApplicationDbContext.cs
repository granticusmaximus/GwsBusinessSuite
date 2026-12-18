using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace GwsBusinessSuite.Infrastructure.Data;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options), IAppDbContext
{
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        SynchronizeNewsItemTimestamps();
        RecordStatusChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        SynchronizeNewsItemTimestamps();
        RecordStatusChanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // Boards' flow metrics: a WikiDatabaseRowStatusChange for every Status/Select value a row gains,
    // loses or changes in this save - here rather than in each of WikiDatabaseService's write paths
    // (save, drag, cell, bulk, import, automation), so none can miss it. The property lookup is
    // synchronous: SQLite's "async" is anyway, and a save touches rows of few databases.
    private void RecordStatusChanges()
    {
        var changed = ChangeTracker.Entries<WikiDatabaseRow>()
            .Where(entry => entry.State == EntityState.Added
                || (entry.State == EntityState.Modified
                    && !string.Equals(entry.OriginalValues.GetValue<string>(nameof(WikiDatabaseRow.PropertyValuesJson)), entry.Entity.PropertyValuesJson, StringComparison.Ordinal)))
            .ToList();
        if (changed.Count == 0) return;

        var databaseIds = changed.Select(entry => entry.Entity.WikiDatabaseId).Distinct().ToList();
        var properties = WikiDatabaseProperties.AsNoTracking()
            .Where(property => databaseIds.Contains(property.WikiDatabaseId)
                && (property.Type == WikiDatabasePropertyTypes.Status || property.Type == WikiDatabasePropertyTypes.Select))
            .Select(property => new { property.Id, property.WikiDatabaseId })
            .ToList();
        if (properties.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var entry in changed)
        {
            var before = entry.State == EntityState.Added
                ? new System.Text.Json.Nodes.JsonObject()
                : WikiPropertyValues.ParseObject(entry.OriginalValues.GetValue<string>(nameof(WikiDatabaseRow.PropertyValuesJson)) ?? "{}");
            var after = WikiPropertyValues.ParseObject(entry.Entity.PropertyValuesJson);
            foreach (var property in properties.Where(property => property.WikiDatabaseId == entry.Entity.WikiDatabaseId))
            {
                var from = WikiPropertyValues.GetText(before, property.Id);
                var to = WikiPropertyValues.GetText(after, property.Id);
                if (string.Equals(from, to, StringComparison.Ordinal)) continue;
                var by = entry.Entity.UpdatedBy ?? entry.Entity.CreatedBy;
                WikiDatabaseRowStatusChanges.Add(new WikiDatabaseRowStatusChange
                {
                    WikiDatabaseId = entry.Entity.WikiDatabaseId,
                    RowId = entry.Entity.Id,
                    PropertyId = property.Id,
                    FromOptionId = from,
                    ToOptionId = to,
                    AtUnixSeconds = now.ToUnixTimeSeconds(),
                    CreatedAt = now,
                    CreatedBy = by
                });
            }
        }
    }

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        Database.BeginTransactionAsync(cancellationToken);

    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ContactActivity> ContactActivities => Set<ContactActivity>();
    public DbSet<ClientPortalLoginToken> ClientPortalLoginTokens => Set<ClientPortalLoginToken>();
    public DbSet<Deal> Deals => Set<Deal>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<TimeEntry> TimeEntries => Set<TimeEntry>();
    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();
    public DbSet<BillingSettings> BillingSettings => Set<BillingSettings>();
    public DbSet<WikiDatabaseRowStatusChange> WikiDatabaseRowStatusChanges => Set<WikiDatabaseRowStatusChange>();
    public DbSet<KanbanBoardSettings> KanbanBoardSettings => Set<KanbanBoardSettings>();
    public DbSet<BoardCardLink> BoardCardLinks => Set<BoardCardLink>();
    public DbSet<BoardCardVote> BoardCardVotes => Set<BoardCardVote>();
    public DbSet<BoardNotification> BoardNotifications => Set<BoardNotification>();
    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
    public DbSet<SupportTicketAttachment> SupportTicketAttachments => Set<SupportTicketAttachment>();
    public DbSet<SupportTicketCannedResponse> SupportTicketCannedResponses => Set<SupportTicketCannedResponse>();
    public DbSet<BookingType> BookingTypes => Set<BookingType>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<BookingCalendarFeed> BookingCalendarFeeds => Set<BookingCalendarFeed>();
    public DbSet<BookingCalendarSettings> BookingCalendarSettings => Set<BookingCalendarSettings>();
    public DbSet<EmailCampaign> EmailCampaigns => Set<EmailCampaign>();
    public DbSet<EmailCampaignStep> EmailCampaignSteps => Set<EmailCampaignStep>();
    public DbSet<EmailCampaignEnrollment> EmailCampaignEnrollments => Set<EmailCampaignEnrollment>();
    public DbSet<EmailCampaignSendLog> EmailCampaignSendLogs => Set<EmailCampaignSendLog>();
    public DbSet<EmailCampaignSubscription> EmailCampaignSubscriptions => Set<EmailCampaignSubscription>();
    public DbSet<ArticleAnnouncement> ArticleAnnouncements => Set<ArticleAnnouncement>();
    public DbSet<ArticleAnnouncementDelivery> ArticleAnnouncementDeliveries => Set<ArticleAnnouncementDelivery>();
    public DbSet<SeoAuditRun> SeoAuditRuns => Set<SeoAuditRun>();
    public DbSet<ContentLocalization> ContentLocalizations => Set<ContentLocalization>();
    public DbSet<WikiPage> WikiPages => Set<WikiPage>();
    public DbSet<WikiPageRevision> WikiPageRevisions => Set<WikiPageRevision>();
    public DbSet<SentinelPageTemplate> SentinelPageTemplates => Set<SentinelPageTemplate>();
    public DbSet<SentinelBlockTemplate> SentinelBlockTemplates => Set<SentinelBlockTemplate>();
    public DbSet<SentinelDatabaseTemplate> SentinelDatabaseTemplates => Set<SentinelDatabaseTemplate>();
    public DbSet<SentinelNavigationEntry> SentinelNavigationEntries => Set<SentinelNavigationEntry>();
    public DbSet<SentinelSavedSearch> SentinelSavedSearches => Set<SentinelSavedSearch>();
    public DbSet<CameraFavorite> CameraFavorites => Set<CameraFavorite>();
    public DbSet<CameraSourceReview> CameraSourceReviews => Set<CameraSourceReview>();
    public DbSet<NewsWatchSettings> NewsWatchSettings => Set<NewsWatchSettings>();
    public DbSet<NewsReadMark> NewsReadMarks => Set<NewsReadMark>();
    public DbSet<SavedNewsArticle> SavedNewsArticles => Set<SavedNewsArticle>();
    public DbSet<NewsCollectionItem> NewsCollectionItems => Set<NewsCollectionItem>();
    public DbSet<FollowedNewsAuthor> FollowedNewsAuthors => Set<FollowedNewsAuthor>();
    public DbSet<NewsTrendDay> NewsTrendDays => Set<NewsTrendDay>();
    public DbSet<BlueskyPost> BlueskyPosts => Set<BlueskyPost>();
    public DbSet<CivicWatchSettings> CivicWatchSettings => Set<CivicWatchSettings>();
    public DbSet<WatchedBill> WatchedBills => Set<WatchedBill>();
    public DbSet<CivicItemSighting> CivicItemSightings => Set<CivicItemSighting>();
    public DbSet<CivicMeetingDocument> CivicMeetingDocuments => Set<CivicMeetingDocument>();
    public DbSet<CivicWatchUserState> CivicWatchUserStates => Set<CivicWatchUserState>();
    public DbSet<CivicMemberVote> CivicMemberVotes => Set<CivicMemberVote>();
    public DbSet<OverwatchWatchArea> OverwatchWatchAreas => Set<OverwatchWatchArea>();
    public DbSet<OverwatchAreaAlert> OverwatchAreaAlerts => Set<OverwatchAreaAlert>();
    public DbSet<OverwatchTrip> OverwatchTrips => Set<OverwatchTrip>();
    public DbSet<ThreatWatchAsset> ThreatWatchAssets => Set<ThreatWatchAsset>();
    public DbSet<ThreatStackItem> ThreatStackItems => Set<ThreatStackItem>();
    public DbSet<ThreatFinding> ThreatFindings => Set<ThreatFinding>();
    public DbSet<ThreatInvestigation> ThreatInvestigations => Set<ThreatInvestigation>();
    public DbSet<ThreatCase> ThreatCases => Set<ThreatCase>();
    public DbSet<ThreatCaseEntry> ThreatCaseEntries => Set<ThreatCaseEntry>();
    public DbSet<ThreatCaseLink> ThreatCaseLinks => Set<ThreatCaseLink>();
    public DbSet<IntelEntity> IntelEntities => Set<IntelEntity>();
    public DbSet<IntelRead> IntelReads => Set<IntelRead>();
    public DbSet<IntelFact> IntelFacts => Set<IntelFact>();
    public DbSet<IntelMatchDecision> IntelMatchDecisions => Set<IntelMatchDecision>();
    public DbSet<IntelNote> IntelNotes => Set<IntelNote>();
    public DbSet<IntelScreeningBatch> IntelScreeningBatches => Set<IntelScreeningBatch>();
    public DbSet<IntelScreeningRow> IntelScreeningRows => Set<IntelScreeningRow>();
    public DbSet<IntelSearchLog> IntelSearchLogs => Set<IntelSearchLog>();
    public DbSet<IntelBrokerOptOut> IntelBrokerOptOuts => Set<IntelBrokerOptOut>();
    public DbSet<IntelRequirement> IntelRequirements => Set<IntelRequirement>();
    public DbSet<IntelWatch> IntelWatches => Set<IntelWatch>();
    public DbSet<IntelAlert> IntelAlerts => Set<IntelAlert>();
    public DbSet<IntelBrief> IntelBriefs => Set<IntelBrief>();
    public DbSet<IntelLedgerEntry> IntelLedgerEntries => Set<IntelLedgerEntry>();
    public DbSet<IntelForecast> IntelForecasts => Set<IntelForecast>();
    public DbSet<ThreatCaseVerdictRevision> ThreatCaseVerdictRevisions => Set<ThreatCaseVerdictRevision>();
    public DbSet<ThreatWatchIdentity> ThreatWatchIdentities => Set<ThreatWatchIdentity>();
    public DbSet<ThreatWatchIdentityHit> ThreatWatchIdentityHits => Set<ThreatWatchIdentityHit>();
    public DbSet<ThreatMonitorSettings> ThreatMonitorSettings => Set<ThreatMonitorSettings>();
    public DbSet<ThreatIntelUserState> ThreatIntelUserStates => Set<ThreatIntelUserState>();
    public DbSet<SentinelDiscussion> SentinelDiscussions => Set<SentinelDiscussion>();
    public DbSet<SentinelDiscussionComment> SentinelDiscussionComments => Set<SentinelDiscussionComment>();
    public DbSet<SentinelDiscussionReaction> SentinelDiscussionReactions => Set<SentinelDiscussionReaction>();
    public DbSet<SentinelNotification> SentinelNotifications => Set<SentinelNotification>();
    public DbSet<SentinelPageSuggestion> PageSuggestions => Set<SentinelPageSuggestion>();
    public DbSet<SentinelClipToken> SentinelClipTokens => Set<SentinelClipToken>();
    public DbSet<SentinelMailboxSettings> SentinelMailboxSettings => Set<SentinelMailboxSettings>();
    public DbSet<MailServerSettings> MailServerSettings => Set<MailServerSettings>();
    public DbSet<MailAccount> MailAccounts => Set<MailAccount>();
    public DbSet<MailMessageTab> MailMessageTabs => Set<MailMessageTab>();
    public DbSet<MailSenderTab> MailSenderTabs => Set<MailSenderTab>();
    public DbSet<MailRule> MailRules => Set<MailRule>();
    public DbSet<MailRuleSeen> MailRuleSeen => Set<MailRuleSeen>();
    public DbSet<MailScheduledSend> MailScheduledSends => Set<MailScheduledSend>();
    public DbSet<MailSnooze> MailSnoozes => Set<MailSnooze>();
    public DbSet<SentinelInboundEmail> SentinelInboundEmails => Set<SentinelInboundEmail>();
    public DbSet<SupportMailboxSettings> SupportMailboxSettings => Set<SupportMailboxSettings>();
    public DbSet<SupportInboundEmail> SupportInboundEmails => Set<SupportInboundEmail>();
    public DbSet<SentinelPageType> SentinelPageTypes => Set<SentinelPageType>();
    public DbSet<SentinelPageTypeAssignment> SentinelPageTypeAssignments => Set<SentinelPageTypeAssignment>();
    public DbSet<SentinelOfflinePage> SentinelOfflinePages => Set<SentinelOfflinePage>();
    public DbSet<SentinelUnlockGrant> SentinelUnlockGrants => Set<SentinelUnlockGrant>();
    public DbSet<SentinelLockPin> SentinelLockPins => Set<SentinelLockPin>();
    public DbSet<SentinelPasskey> SentinelPasskeys => Set<SentinelPasskey>();
    public DbSet<SentinelDeviceKey> SentinelDeviceKeys => Set<SentinelDeviceKey>();
    public DbSet<PageReminder> PageReminders => Set<PageReminder>();
    public DbSet<OverwatchCameraWatchState> OverwatchCameraWatchStates => Set<OverwatchCameraWatchState>();
    public DbSet<OverwatchIncidentSighting> OverwatchIncidentSightings => Set<OverwatchIncidentSighting>();
    public DbSet<OverwatchBriefingSubscription> OverwatchBriefingSubscriptions => Set<OverwatchBriefingSubscription>();
    public DbSet<OverwatchMapNote> OverwatchMapNotes => Set<OverwatchMapNote>();
    public DbSet<OverwatchMapNoteMedia> OverwatchMapNoteMedia => Set<OverwatchMapNoteMedia>();
    public DbSet<UserShortcut> UserShortcuts => Set<UserShortcut>();
    public DbSet<AdminListView> AdminListViews => Set<AdminListView>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<UserNotificationState> UserNotificationStates => Set<UserNotificationState>();
    public DbSet<WebPushSubscription> WebPushSubscriptions => Set<WebPushSubscription>();
    public DbSet<LogIssue> LogIssues => Set<LogIssue>();
    public DbSet<LogOccurrence> LogOccurrences => Set<LogOccurrence>();
    public DbSet<WebPushKey> WebPushKeys => Set<WebPushKey>();
    public DbSet<SentinelQuestion> SentinelQuestions => Set<SentinelQuestion>();
    public DbSet<PageTag> PageTags => Set<PageTag>();
    public DbSet<PageView> PageViews => Set<PageView>();
    public DbSet<SentinelWorkspaceMember> SentinelWorkspaceMembers => Set<SentinelWorkspaceMember>();
    public DbSet<SentinelWorkspace> SentinelWorkspaces => Set<SentinelWorkspace>();
    public DbSet<SentinelAccessRequest> SentinelAccessRequests => Set<SentinelAccessRequest>();
    public DbSet<SentinelAccessLogEntry> SentinelAccessLog => Set<SentinelAccessLogEntry>();
    public DbSet<SentinelWorkspaceMembership> SentinelWorkspaceMemberships => Set<SentinelWorkspaceMembership>();
    public DbSet<SentinelResourcePermission> SentinelResourcePermissions => Set<SentinelResourcePermission>();
    public DbSet<SentinelPublicShare> SentinelPublicShares => Set<SentinelPublicShare>();
    public DbSet<SentinelPresenceLease> SentinelPresenceLeases => Set<SentinelPresenceLease>();
    public DbSet<SentinelAiRun> SentinelAiRuns => Set<SentinelAiRun>();
    public DbSet<SentinelAgentAction> SentinelAgentActions => Set<SentinelAgentAction>();
    public DbSet<SentinelAgentMemory> SentinelAgentMemories => Set<SentinelAgentMemory>();
    public DbSet<SentinelImportedFile> SentinelImportedFiles => Set<SentinelImportedFile>();
    public DbSet<WikiDatabase> WikiDatabases => Set<WikiDatabase>();
    public DbSet<WikiDatabaseProperty> WikiDatabaseProperties => Set<WikiDatabaseProperty>();
    public DbSet<WikiDatabaseRow> WikiDatabaseRows => Set<WikiDatabaseRow>();
    public DbSet<WikiDatabaseRowTemplate> WikiDatabaseRowTemplates => Set<WikiDatabaseRowTemplate>();
    public DbSet<WikiDatabaseRowRecurrence> WikiDatabaseRowRecurrences => Set<WikiDatabaseRowRecurrence>();
    public DbSet<WikiDatabaseRowRevision> WikiDatabaseRowRevisions => Set<WikiDatabaseRowRevision>();
    public DbSet<WikiDatabaseView> WikiDatabaseViews => Set<WikiDatabaseView>();
    public DbSet<WikiDatabaseViewPersonalization> WikiDatabaseViewPersonalizations => Set<WikiDatabaseViewPersonalization>();
    public DbSet<CmsSite> CmsSites => Set<CmsSite>();
    public DbSet<CmsPage> CmsPages => Set<CmsPage>();
    public DbSet<CmsPageCategory> CmsPageCategories => Set<CmsPageCategory>();
    public DbSet<CmsPageProperty> CmsPageProperties => Set<CmsPageProperty>();
    public DbSet<GlobalBlock> GlobalBlocks => Set<GlobalBlock>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<FormSubmission> FormSubmissions => Set<FormSubmission>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<DockerHealthAlert> DockerHealthAlerts => Set<DockerHealthAlert>();
    public DbSet<DockerActionLog> DockerActionLogs => Set<DockerActionLog>();
    public DbSet<DigitalOceanSettings> DigitalOceanSettings => Set<DigitalOceanSettings>();
    public DbSet<CmsPageRevision> CmsPageRevisions => Set<CmsPageRevision>();
    public DbSet<AffiliateOffer> AffiliateOffers => Set<AffiliateOffer>();
    public DbSet<SeoArticleDraft> SeoArticleDrafts => Set<SeoArticleDraft>();
    public DbSet<SeoArticleSeries> SeoArticleSeries => Set<SeoArticleSeries>();
    public DbSet<ContentStudioJob> ContentStudioJobs => Set<ContentStudioJob>();
    public DbSet<ContentStudioModelOutcome> ContentStudioModelOutcomes => Set<ContentStudioModelOutcome>();
    public DbSet<ContentStudioEditorialMemory> ContentStudioEditorialMemories => Set<ContentStudioEditorialMemory>();
    public DbSet<SeoArticleAffiliatePlacement> SeoArticleAffiliatePlacements => Set<SeoArticleAffiliatePlacement>();
    public DbSet<SeoArticleAffiliateInteraction> SeoArticleAffiliateInteractions => Set<SeoArticleAffiliateInteraction>();
    public DbSet<SeoArticleWorkflowEvent> SeoArticleWorkflowEvents => Set<SeoArticleWorkflowEvent>();
    public DbSet<SeoArticleDraftRevision> SeoArticleDraftRevisions => Set<SeoArticleDraftRevision>();
    public DbSet<CjConnectorSettings> CjConnectorSettings => Set<CjConnectorSettings>();
    public DbSet<SiteSettings> SiteSettings => Set<SiteSettings>();
    public DbSet<Article> Articles => Set<Article>();
    public DbSet<ArticleRevision> ArticleRevisions => Set<ArticleRevision>();
    public DbSet<ArticleCategory> ArticleCategories => Set<ArticleCategory>();
    public DbSet<ArticleAffiliatePlacement> ArticleAffiliatePlacements => Set<ArticleAffiliatePlacement>();
    public DbSet<ArticleAffiliateRotation> ArticleAffiliateRotations => Set<ArticleAffiliateRotation>();
    public DbSet<ArticleAffiliateSuggestion> ArticleAffiliateSuggestions => Set<ArticleAffiliateSuggestion>();
    public DbSet<ArticleAffiliateClick> ArticleAffiliateClicks => Set<ArticleAffiliateClick>();
    public DbSet<CjCommissionRecord> CjCommissionRecords => Set<CjCommissionRecord>();
    public DbSet<WebAnalyticsEvent> WebAnalyticsEvents => Set<WebAnalyticsEvent>();
    public DbSet<BusinessIntelligenceWidget> BusinessIntelligenceWidgets => Set<BusinessIntelligenceWidget>();
    public DbSet<BiReportSubscription> BiReportSubscriptions => Set<BiReportSubscription>();
    public DbSet<MindMap> MindMaps => Set<MindMap>();
    public DbSet<RewireSettings> RewireSettings => Set<RewireSettings>();
    public DbSet<RewireLoop> RewireLoops => Set<RewireLoop>();
    public DbSet<RewireCheckIn> RewireCheckIns => Set<RewireCheckIn>();
    public DbSet<RewireEvent> RewireEvents => Set<RewireEvent>();
    public DbSet<RewireExercise> RewireExercises => Set<RewireExercise>();
    public DbSet<RewireEnrollment> RewireEnrollments => Set<RewireEnrollment>();
    public DbSet<RewireAssignment> RewireAssignments => Set<RewireAssignment>();
    public DbSet<RewireGoal> RewireGoals => Set<RewireGoal>();
    public DbSet<RewireGoalEntry> RewireGoalEntries => Set<RewireGoalEntry>();
    public DbSet<RewireCoachSession> RewireCoachSessions => Set<RewireCoachSession>();
    public DbSet<RewireCoachMessage> RewireCoachMessages => Set<RewireCoachMessage>();
    public DbSet<RewireWeeklyReview> RewireWeeklyReviews => Set<RewireWeeklyReview>();
    public DbSet<AnalyticsGoal> AnalyticsGoals => Set<AnalyticsGoal>();
    public DbSet<AnalyticsFunnel> AnalyticsFunnels => Set<AnalyticsFunnel>();
    public DbSet<AnalyticsFunnelStep> AnalyticsFunnelSteps => Set<AnalyticsFunnelStep>();
    public DbSet<AnalyticsSegment> AnalyticsSegments => Set<AnalyticsSegment>();
    public DbSet<AnalyticsSegmentRule> AnalyticsSegmentRules => Set<AnalyticsSegmentRule>();
    public DbSet<AnalyticsAnnotation> AnalyticsAnnotations => Set<AnalyticsAnnotation>();
    public DbSet<AnalyticsReportSchedule> AnalyticsReportSchedules => Set<AnalyticsReportSchedule>();
    public DbSet<SocialAccount> SocialAccounts => Set<SocialAccount>();
    public DbSet<SocialPost> SocialPosts => Set<SocialPost>();
    public DbSet<SocialPostTarget> SocialPostTargets => Set<SocialPostTarget>();
    public DbSet<SocialPostAlert> SocialPostAlerts => Set<SocialPostAlert>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<DeveloperApiKey> DeveloperApiKeys => Set<DeveloperApiKey>();
    public DbSet<SemanticSearchDocument> SemanticSearchDocuments => Set<SemanticSearchDocument>();
    public DbSet<WatchedTopic> WatchedTopics => Set<WatchedTopic>();
    public DbSet<NewsItem> NewsItems => Set<NewsItem>();
    public DbSet<LocalEvent> LocalEvents => Set<LocalEvent>();
    public DbSet<SentinelCommandDefinition> SentinelCommandDefinitions => Set<SentinelCommandDefinition>();
    public DbSet<SentinelAgentPreference> SentinelAgentPreferences => Set<SentinelAgentPreference>();
    public DbSet<SentinelRoutine> SentinelRoutines => Set<SentinelRoutine>();
    public DbSet<SentinelRoutingScore> SentinelRoutingScores => Set<SentinelRoutingScore>();
    public DbSet<SentinelRepoIndexEntry> SentinelRepoIndexEntries => Set<SentinelRepoIndexEntry>();
    public DbSet<SentinelEvaluationRun> SentinelEvaluationRuns => Set<SentinelEvaluationRun>();
    public DbSet<AnalyticsExclusionRule> AnalyticsExclusionRules => Set<AnalyticsExclusionRule>();
    public DbSet<AnalyticsExclusionLog> AnalyticsExclusionLogs => Set<AnalyticsExclusionLog>();
    public DbSet<AnalyticsAttributionRecord> AnalyticsAttributionRecords => Set<AnalyticsAttributionRecord>();
    public DbSet<AnalyticsDailyRollup> AnalyticsDailyRollups => Set<AnalyticsDailyRollup>();
    public DbSet<SocialCampaignTemplate> SocialCampaignTemplates => Set<SocialCampaignTemplate>();
    public DbSet<SocialInboxItem> SocialInboxItems => Set<SocialInboxItem>();
    public DbSet<SentinelMiss> SentinelMisses => Set<SentinelMiss>();
    public DbSet<SentinelStandingQuestion> SentinelStandingQuestions => Set<SentinelStandingQuestion>();
    public DbSet<SentinelEvent> SentinelEvents => Set<SentinelEvent>();
    public DbSet<SentinelEventRule> SentinelEventRules => Set<SentinelEventRule>();
    public DbSet<SentinelCommitment> SentinelCommitments => Set<SentinelCommitment>();
    public DbSet<SentinelCommitmentScan> SentinelCommitmentScans => Set<SentinelCommitmentScan>();
    public DbSet<AiModelChange> AiModelChanges => Set<AiModelChange>();
    public DbSet<SentinelReplayScore> SentinelReplayScores => Set<SentinelReplayScore>();
    public DbSet<SentinelDecision> SentinelDecisions => Set<SentinelDecision>();
    public DbSet<SentinelTrust> SentinelTrusts => Set<SentinelTrust>();
    public DbSet<SentinelMission> SentinelMissions => Set<SentinelMission>();
    public DbSet<SentinelMissionReading> SentinelMissionReadings => Set<SentinelMissionReading>();
    public DbSet<SentinelLesson> SentinelLessons => Set<SentinelLesson>();
    public DbSet<SentinelPlaybook> SentinelPlaybooks => Set<SentinelPlaybook>();
    public DbSet<SentinelRehearsal> SentinelRehearsals => Set<SentinelRehearsal>();
    public DbSet<PodcastShow> PodcastShows => Set<PodcastShow>();
    public DbSet<PodcastEpisode> PodcastEpisodes => Set<PodcastEpisode>();
    public DbSet<CmsKnowledgeSource> CmsKnowledgeSources => Set<CmsKnowledgeSource>();
    public DbSet<CmsKnowledgeEntry> CmsKnowledgeEntries => Set<CmsKnowledgeEntry>();
    public DbSet<AppGenerationRequest> AppGenerationRequests => Set<AppGenerationRequest>();
    public DbSet<AppGenerationMessage> AppGenerationMessages => Set<AppGenerationMessage>();
    public DbSet<LiveShowSession> LiveShowSessions => Set<LiveShowSession>();
    public DbSet<LiveShowRecording> LiveShowRecordings => Set<LiveShowRecording>();
    public DbSet<PodcastListenProgress> PodcastListenProgresses => Set<PodcastListenProgress>();
    public DbSet<AutomationWorkflow> AutomationWorkflows => Set<AutomationWorkflow>();
    public DbSet<AutomationNode> AutomationNodes => Set<AutomationNode>();
    public DbSet<AutomationConnection> AutomationConnections => Set<AutomationConnection>();
    public DbSet<AutomationWorkflowVersion> AutomationWorkflowVersions => Set<AutomationWorkflowVersion>();
    public DbSet<AutomationCredential> AutomationCredentials => Set<AutomationCredential>();
    public DbSet<AppUserDevice> AppUserDevices => Set<AppUserDevice>();
    public DbSet<AutomationExecution> AutomationExecutions => Set<AutomationExecution>();
    public DbSet<AutomationNodeExecution> AutomationNodeExecutions => Set<AutomationNodeExecution>();
    public DbSet<AutomationFailureAcknowledgement> AutomationFailureAcknowledgements => Set<AutomationFailureAcknowledgement>();
    public DbSet<AutomationWorkflowTemplate> AutomationWorkflowTemplates => Set<AutomationWorkflowTemplate>();
    public DbSet<SecurityAuditEvent> SecurityAuditEvents => Set<SecurityAuditEvent>();
    public DbSet<PrivacyRetentionPolicy> PrivacyRetentionPolicies => Set<PrivacyRetentionPolicy>();
    public DbSet<PrivacyRequest> PrivacyRequests => Set<PrivacyRequest>();
    public DbSet<SecurityIncident> SecurityIncidents => Set<SecurityIncident>();
    public DbSet<SecurityIncidentUpdate> SecurityIncidentUpdates => Set<SecurityIncidentUpdate>();
    public DbSet<CongressionalFloorTranscript> CongressionalFloorTranscripts => Set<CongressionalFloorTranscript>();
    public DbSet<WikiSyncedBlockSource> WikiSyncedBlockSources => Set<WikiSyncedBlockSource>();
    public DbSet<MobileDeviceRegistration> MobileDeviceRegistrations => Set<MobileDeviceRegistration>();
    public DbSet<MemberProfile> MemberProfiles => Set<MemberProfile>();
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<DepartmentMembership> DepartmentMemberships => Set<DepartmentMembership>();
    public DbSet<ActivityEvent> ActivityEvents => Set<ActivityEvent>();
    public DbSet<ChatThread> ChatThreads => Set<ChatThread>();
    public DbSet<ChatThreadParticipant> ChatThreadParticipants => Set<ChatThreadParticipant>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<ChatMessageAttachment> ChatMessageAttachments => Set<ChatMessageAttachment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Contact>().HasIndex(x => x.Status);
        modelBuilder.Entity<Contact>().HasIndex(x => x.TrashedAt);
        // CrmService.GetDashboardAsync/ListDueFollowUpsAsync both filter on this - see the
        // materialize-then-filter comments there for why the index doesn't remove that step
        // (SQLite/EF Core can't translate a DateTimeOffset range comparison), but it still
        // speeds up TrashedAt == null lookups the query planner can combine it with.
        modelBuilder.Entity<Contact>().HasIndex(x => x.FollowUpDate);
        // NOCASE matches the case-insensitive comparison CrmService.FindOrCreateContactAsync and
        // BookingService already do in C# (Email.ToLower() == ...) - without it, this index would
        // only catch exact-case duplicates and the two services' own case-insensitive intent
        // would be unenforced at the one layer that can actually prevent a race: two
        // near-simultaneous requests with the same email both passing the check-then-insert
        // lookup before either commits. Filtered to active, non-null emails so a trashed
        // contact's email doesn't block reusing it, and multiple contacts with no email at all
        // remain unaffected (already excluded by "Email IS NOT NULL").
        modelBuilder.Entity<Contact>().Property(x => x.Email).UseCollation("NOCASE");
        modelBuilder.Entity<Contact>().HasIndex(x => x.Email)
            .IsUnique()
            .HasFilter("TrashedAt IS NULL AND Email IS NOT NULL");
        modelBuilder.Entity<ContactActivity>()
            .HasOne<Contact>()
            .WithMany()
            .HasForeignKey(x => x.ContactId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ContactActivity>().HasIndex(x => new { x.ContactId, x.CreatedAt });

        modelBuilder.Entity<Deal>()
            .HasOne<Contact>()
            .WithMany()
            .HasForeignKey(x => x.ContactId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Deal>().HasIndex(x => x.ContactId);
        modelBuilder.Entity<Deal>().HasIndex(x => x.Stage);
        modelBuilder.Entity<Deal>().HasIndex(x => x.CreatedAtUnixSeconds);

        modelBuilder.Entity<Invoice>()
            .HasOne<Contact>()
            .WithMany()
            .HasForeignKey(x => x.ContactId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Invoice>().HasIndex(x => x.ContactId);
        modelBuilder.Entity<Invoice>().HasIndex(x => x.Status);
        modelBuilder.Entity<Invoice>().HasIndex(x => x.StripeInvoiceId).IsUnique();

        modelBuilder.Entity<InvoiceLineItem>()
            .HasOne(x => x.Invoice)
            .WithMany(x => x.LineItems)
            .HasForeignKey(x => x.InvoiceId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<InvoiceLineItem>().HasIndex(x => x.InvoiceId);

        modelBuilder.Entity<SupportTicket>()
            .HasOne<Contact>()
            .WithMany()
            .HasForeignKey(x => x.ContactId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SupportTicket>().HasIndex(x => x.ContactId);
        modelBuilder.Entity<SupportTicket>().HasIndex(x => x.Status);

        modelBuilder.Entity<SupportTicketMessage>()
            .HasOne(x => x.Ticket)
            .WithMany(x => x.Messages)
            .HasForeignKey(x => x.TicketId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SupportTicketMessage>().HasIndex(x => x.TicketId);

        modelBuilder.Entity<SupportTicketAttachment>()
            .HasOne(x => x.Message)
            .WithMany(x => x.Attachments)
            .HasForeignKey(x => x.MessageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SupportTicketAttachment>().HasIndex(x => x.MessageId);

        modelBuilder.Entity<BookingType>().HasIndex(x => x.Slug).IsUnique();

        modelBuilder.Entity<Booking>()
            .HasOne<BookingType>()
            .WithMany()
            .HasForeignKey(x => x.BookingTypeId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Booking>().HasIndex(x => x.BookingTypeId);
        modelBuilder.Entity<Booking>().HasIndex(x => x.ManageTokenHash).IsUnique();
        modelBuilder.Entity<Booking>().HasIndex(x => new { x.BookingTypeId, x.StartsAt });
        modelBuilder.Entity<BookingCalendarSettings>().HasIndex(x => x.ExportTokenHash);

        modelBuilder.Entity<EmailCampaignStep>()
            .HasOne(x => x.Campaign)
            .WithMany(x => x.Steps)
            .HasForeignKey(x => x.CampaignId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<EmailCampaignStep>().HasIndex(x => new { x.CampaignId, x.StepOrder });

        modelBuilder.Entity<EmailCampaignEnrollment>()
            .HasOne<EmailCampaign>()
            .WithMany()
            .HasForeignKey(x => x.CampaignId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<EmailCampaignEnrollment>().HasIndex(x => new { x.CampaignId, x.ContactId }).IsUnique();
        modelBuilder.Entity<EmailCampaignEnrollment>().HasIndex(x => x.Status);

        modelBuilder.Entity<EmailCampaign>().HasIndex(x => x.Kind);
        modelBuilder.Entity<EmailCampaignSubscription>()
            .HasOne<EmailCampaign>()
            .WithMany()
            .HasForeignKey(x => x.CampaignId)
            .OnDelete(DeleteBehavior.Cascade);
        // Erasing a contact (Privacy Operations) takes their subscriptions with it.
        modelBuilder.Entity<EmailCampaignSubscription>()
            .HasOne<Contact>()
            .WithMany()
            .HasForeignKey(x => x.ContactId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<EmailCampaignSubscription>().HasIndex(x => new { x.CampaignId, x.ContactId }).IsUnique();
        modelBuilder.Entity<EmailCampaignSubscription>().HasIndex(x => new { x.CampaignId, x.Status });
        modelBuilder.Entity<ArticleAnnouncement>()
            .HasOne<EmailCampaign>()
            .WithMany()
            .HasForeignKey(x => x.CampaignId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAnnouncement>().HasIndex(x => new { x.CampaignId, x.ArticleId }).IsUnique();
        modelBuilder.Entity<ArticleAnnouncement>().HasIndex(x => new { x.Status, x.DueAtUnixSeconds });
        modelBuilder.Entity<ArticleAnnouncementDelivery>()
            .HasOne<ArticleAnnouncement>()
            .WithMany()
            .HasForeignKey(x => x.AnnouncementId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAnnouncementDelivery>()
            .HasOne<EmailCampaignSubscription>()
            .WithMany()
            .HasForeignKey(x => x.SubscriptionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAnnouncementDelivery>().HasIndex(x => new { x.AnnouncementId, x.SubscriptionId }).IsUnique();

        modelBuilder.Entity<EmailCampaignSendLog>()
            .HasOne<EmailCampaignEnrollment>()
            .WithMany()
            .HasForeignKey(x => x.EnrollmentId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<EmailCampaignSendLog>().HasIndex(x => x.EnrollmentId);

        modelBuilder.Entity<SeoAuditRun>().HasIndex(x => new { x.ContentType, x.ContentId });

        // Unique, unlike SeoAuditRun's index - one row per (content, language), not a history.
        modelBuilder.Entity<ContentLocalization>().HasIndex(x => new { x.ContentType, x.ContentId, x.LanguageCode }).IsUnique();

        modelBuilder.Entity<MediaAsset>().HasIndex(x => x.CreatedAt);
        modelBuilder.Entity<WatchedTopic>().HasIndex(x => x.IsActive);

        modelBuilder.Entity<WikiPage>().HasIndex(x => x.Slug).IsUnique();
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.NotionExportId).IsUnique();
        modelBuilder.Entity<WikiPage>().Property(x => x.NotionExportId).HasMaxLength(80);
        modelBuilder.Entity<WikiDatabase>().HasIndex(x => x.NotionExportId).IsUnique();
        modelBuilder.Entity<WikiDatabase>().Property(x => x.NotionExportId).HasMaxLength(80);
        modelBuilder.Entity<WikiDatabaseRow>().HasIndex(x => x.NotionExportId).IsUnique();
        modelBuilder.Entity<WikiDatabaseRow>().Property(x => x.NotionExportId).HasMaxLength(80);
        modelBuilder.Entity<WikiPage>().Property(x => x.ContentVersion)
            .HasDefaultValue(1L)
            .IsConcurrencyToken();
        modelBuilder.Entity<WikiPageRevision>()
            .HasOne(x => x.WikiPage)
            .WithMany(x => x.Revisions)
            .HasForeignKey(x => x.WikiPageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiPageRevision>().HasIndex(x => new { x.WikiPageId, x.RevisionNumber }).IsUnique();
        modelBuilder.Entity<SentinelPageTemplate>().HasIndex(x => x.NormalizedName).IsUnique();
        modelBuilder.Entity<SentinelPageTemplate>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<SentinelPageTemplate>().Property(x => x.NormalizedName).HasMaxLength(120);
        modelBuilder.Entity<SentinelPageTemplate>().Property(x => x.PageTitle).HasMaxLength(240);
        modelBuilder.Entity<SentinelBlockTemplate>().HasIndex(x => x.NormalizedName).IsUnique();
        modelBuilder.Entity<SentinelBlockTemplate>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<SentinelBlockTemplate>().Property(x => x.NormalizedName).HasMaxLength(120);
        modelBuilder.Entity<SentinelImportedFile>().HasIndex(x => x.NotionBlockId).IsUnique();
        modelBuilder.Entity<SentinelImportedFile>().Property(x => x.NotionBlockId).HasMaxLength(80);
        modelBuilder.Entity<SentinelImportedFile>().Property(x => x.FileName).HasMaxLength(255);
        modelBuilder.Entity<SentinelImportedFile>().Property(x => x.ContentType).HasMaxLength(120);
        modelBuilder.Entity<SentinelDatabaseTemplate>().HasIndex(x => x.NormalizedName).IsUnique();
        modelBuilder.Entity<SentinelDatabaseTemplate>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<SentinelDatabaseTemplate>().Property(x => x.NormalizedName).HasMaxLength(120);
        modelBuilder.Entity<SentinelDatabaseTemplate>().Property(x => x.DatabaseTitle).HasMaxLength(240);
        modelBuilder.Entity<AutomationWorkflowTemplate>().HasIndex(x => x.NormalizedName).IsUnique();
        modelBuilder.Entity<AutomationWorkflowTemplate>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<AutomationWorkflowTemplate>().Property(x => x.NormalizedName).HasMaxLength(120);
        modelBuilder.Entity<SentinelNavigationEntry>()
            .HasIndex(x => new { x.Username, x.IsDatabase, x.TargetId })
            .IsUnique();
        modelBuilder.Entity<SentinelNavigationEntry>().HasIndex(x => new { x.Username, x.IsFavorite });
        modelBuilder.Entity<SentinelNavigationEntry>().HasIndex(x => new { x.Username, x.LastOpenedAt });
        modelBuilder.Entity<SentinelSavedSearch>().HasIndex(x => new { x.Username, x.CreatedAt });
        modelBuilder.Entity<CameraFavorite>().HasIndex(x => new { x.Username, x.CameraId }).IsUnique();
        modelBuilder.Entity<CameraFavorite>().HasIndex(x => new { x.Username, x.CreatedAt });
        modelBuilder.Entity<CameraSourceReview>().HasIndex(x => x.SourceName).IsUnique();
        modelBuilder.Entity<NewsReadMark>().HasIndex(x => new { x.Username, x.UrlHash }).IsUnique();
        modelBuilder.Entity<SavedNewsArticle>().HasIndex(x => new { x.Username, x.UrlHash }).IsUnique();
        modelBuilder.Entity<NewsCollectionItem>().HasIndex(x => new { x.Username, x.CollectionKey, x.SavedNewsArticleId }).IsUnique();
        modelBuilder.Entity<NewsCollectionItem>().Property(x => x.Username).HasMaxLength(100);
        modelBuilder.Entity<NewsCollectionItem>().Property(x => x.CollectionName).HasMaxLength(100);
        modelBuilder.Entity<NewsCollectionItem>().Property(x => x.CollectionKey).HasMaxLength(100);
        modelBuilder.Entity<NewsCollectionItem>().HasOne(x => x.SavedNewsArticle).WithMany()
            .HasForeignKey(x => x.SavedNewsArticleId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<FollowedNewsAuthor>().HasIndex(x => new { x.Username, x.Name }).IsUnique();
        modelBuilder.Entity<NewsTrendDay>().HasIndex(x => new { x.TopicKey, x.Day }).IsUnique();
        modelBuilder.Entity<BlueskyPost>().HasIndex(x => new { x.TopicId, x.Uri }).IsUnique();
        modelBuilder.Entity<BlueskyPost>().HasIndex(x => new { x.TopicId, x.PostedAtUnixSeconds });
        modelBuilder.Entity<WatchedBill>().HasIndex(x => new { x.Jurisdiction, x.BillType, x.Number, x.Congress }).IsUnique();
        modelBuilder.Entity<CivicItemSighting>().HasIndex(x => x.ItemKey).IsUnique();
        modelBuilder.Entity<CivicMeetingDocument>().HasIndex(x => x.Url).IsUnique();
        modelBuilder.Entity<CivicWatchSettings>().HasIndex(x => x.Username);
        modelBuilder.Entity<CivicWatchUserState>().HasIndex(x => x.Username).IsUnique();
        modelBuilder.Entity<CivicWatchUserState>().HasIndex(x => x.CalendarToken).IsUnique();
        modelBuilder.Entity<CivicMemberVote>().HasIndex(x => new { x.MemberId, x.RollCallKey }).IsUnique();
        modelBuilder.Entity<OverwatchWatchArea>().HasIndex(x => x.Username);
        modelBuilder.Entity<OverwatchAreaAlert>().HasIndex(x => new { x.Username, x.ReadAt });
        modelBuilder.Entity<OverwatchTrip>().HasIndex(x => x.Username);
        modelBuilder.Entity<ThreatWatchAsset>().HasIndex(x => x.Value).IsUnique();
        modelBuilder.Entity<ThreatWatchAsset>().Property(x => x.Value).HasMaxLength(255);
        modelBuilder.Entity<ThreatStackItem>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<ThreatFinding>().HasIndex(x => x.Key).IsUnique();
        modelBuilder.Entity<ThreatFinding>().Property(x => x.Key).HasMaxLength(400);
        modelBuilder.Entity<ThreatFinding>().HasIndex(x => new { x.ResolvedAt, x.Severity });
        modelBuilder.Entity<ThreatInvestigation>().Property(x => x.Query).HasMaxLength(500);
        modelBuilder.Entity<ThreatCase>().HasIndex(x => x.CreatedBy);
        // Knowledge graph (10-12-26): every query filters by owner first.
        modelBuilder.Entity<IntelEntity>().HasIndex(x => new { x.CreatedBy, x.Kind, x.Key }).IsUnique();
        modelBuilder.Entity<IntelEntity>().Property(x => x.Kind).HasMaxLength(40);
        modelBuilder.Entity<IntelEntity>().Property(x => x.Name).HasMaxLength(300);
        modelBuilder.Entity<IntelEntity>().Property(x => x.Key).HasMaxLength(300);
        modelBuilder.Entity<IntelEntity>().Property(x => x.SourceKey).HasMaxLength(200);
        modelBuilder.Entity<IntelRead>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<IntelRead>().Property(x => x.Source).HasMaxLength(80);
        modelBuilder.Entity<IntelRead>().Property(x => x.Url).HasMaxLength(1000);
        modelBuilder.Entity<IntelRead>().Property(x => x.ContentSha256).HasMaxLength(64);
        modelBuilder.Entity<IntelFact>().HasIndex(x => new { x.CreatedBy, x.SubjectId });
        modelBuilder.Entity<IntelFact>().HasIndex(x => new { x.CreatedBy, x.ObjectId });
        modelBuilder.Entity<IntelFact>().Property(x => x.Relation).HasMaxLength(80);
        modelBuilder.Entity<IntelFact>().Property(x => x.Value).HasMaxLength(1000);
        modelBuilder.Entity<IntelMatchDecision>().HasIndex(x => new { x.CreatedBy, x.EntityA, x.EntityB }).IsUnique();
        modelBuilder.Entity<IntelMatchDecision>().Property(x => x.Reasons).HasMaxLength(1000);
        modelBuilder.Entity<IntelNote>().HasIndex(x => new { x.CreatedBy, x.EntityId });
        modelBuilder.Entity<IntelNote>().Property(x => x.Text).HasMaxLength(2000);
        modelBuilder.Entity<IntelSearchLog>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.Kind).HasMaxLength(40);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.Query).HasMaxLength(500);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.Purpose).HasMaxLength(500);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.SubjectKey).HasMaxLength(200);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.Flag).HasMaxLength(40);
        modelBuilder.Entity<IntelSearchLog>().Property(x => x.ExtraReasons).HasMaxLength(2000);
        modelBuilder.Entity<IntelBrokerOptOut>().HasIndex(x => new { x.CreatedBy, x.SubjectKey, x.Domain }).IsUnique();
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.SubjectKey).HasMaxLength(200);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.SubjectName).HasMaxLength(200);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.Domain).HasMaxLength(120);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.SiteName).HasMaxLength(120);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.Status).HasMaxLength(30);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.IndexedUrl).HasMaxLength(500);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.RemovalUrl).HasMaxLength(500);
        modelBuilder.Entity<IntelBrokerOptOut>().Property(x => x.Notes).HasMaxLength(1000);
        modelBuilder.Entity<IntelRequirement>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<IntelRequirement>().Property(x => x.Question).HasMaxLength(500);
        modelBuilder.Entity<IntelRequirement>().Property(x => x.Status).HasMaxLength(20);
        modelBuilder.Entity<IntelRequirement>().Property(x => x.Assessment).HasMaxLength(2000);
        modelBuilder.Entity<IntelWatch>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<IntelWatch>().Property(x => x.Kind).HasMaxLength(20);
        modelBuilder.Entity<IntelWatch>().Property(x => x.Text).HasMaxLength(200);
        modelBuilder.Entity<IntelWatch>().Property(x => x.Relation).HasMaxLength(80);
        modelBuilder.Entity<IntelWatch>().Property(x => x.Label).HasMaxLength(300);
        modelBuilder.Entity<IntelWatch>().Property(x => x.RecheckPurpose).HasMaxLength(500);
        modelBuilder.Entity<IntelScreeningBatch>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<IntelScreeningBatch>().Property(x => x.FileName).HasMaxLength(200);
        modelBuilder.Entity<IntelScreeningBatch>().Property(x => x.Purpose).HasMaxLength(500);
        modelBuilder.Entity<IntelScreeningBatch>().Property(x => x.Notes).HasMaxLength(4000);
        modelBuilder.Entity<IntelScreeningRow>().HasIndex(x => new { x.CreatedBy, x.BatchId });
        modelBuilder.Entity<IntelScreeningRow>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<IntelScreeningRow>().Property(x => x.Country).HasMaxLength(80);
        modelBuilder.Entity<IntelScreeningRow>().Property(x => x.Status).HasMaxLength(20);
        modelBuilder.Entity<IntelScreeningRow>().Property(x => x.Note).HasMaxLength(1000);
        modelBuilder.Entity<IntelScreeningRow>().Property(x => x.ReviewedBy).HasMaxLength(200);
        modelBuilder.Entity<IntelAlert>().HasIndex(x => new { x.CreatedBy, x.WatchId, x.FactId }).IsUnique();
        modelBuilder.Entity<IntelAlert>().Property(x => x.Title).HasMaxLength(300);
        modelBuilder.Entity<IntelAlert>().Property(x => x.Explanation).HasMaxLength(2000);
        modelBuilder.Entity<IntelBrief>().HasIndex(x => new { x.CreatedBy, x.Day }).IsUnique();
        modelBuilder.Entity<IntelBrief>().Property(x => x.Day).HasMaxLength(10);
        modelBuilder.Entity<IntelBrief>().Property(x => x.Bluf).HasMaxLength(1000);
        modelBuilder.Entity<IntelBrief>().Property(x => x.Status).HasMaxLength(20);
        modelBuilder.Entity<IntelLedgerEntry>().HasIndex(x => new { x.CreatedBy, x.Seq }).IsUnique();
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.Kind).HasMaxLength(40);
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.Summary).HasMaxLength(500);
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.SubjectRef).HasMaxLength(100);
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.PayloadSha256).HasMaxLength(64);
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.PreviousHash).HasMaxLength(64);
        modelBuilder.Entity<IntelLedgerEntry>().Property(x => x.Hash).HasMaxLength(64);
        modelBuilder.Entity<IntelForecast>().HasIndex(x => new { x.CreatedBy, x.RequirementId });
        modelBuilder.Entity<IntelForecast>().Property(x => x.Forecaster).HasMaxLength(40);
        modelBuilder.Entity<IntelForecast>().Property(x => x.ResolveBy).HasMaxLength(10);
        modelBuilder.Entity<IntelForecast>().Property(x => x.Rationale).HasMaxLength(1000);
        modelBuilder.Entity<ThreatCase>().Property(x => x.Title).HasMaxLength(200);
        modelBuilder.Entity<ThreatCaseEntry>().HasIndex(x => x.CaseId);
        modelBuilder.Entity<ThreatCaseEntry>().Property(x => x.Title).HasMaxLength(500);
        modelBuilder.Entity<ThreatCaseEntry>().Property(x => x.Verdict).IsConcurrencyToken();
        modelBuilder.Entity<ThreatCaseLink>().HasIndex(x => x.CaseId);
        modelBuilder.Entity<ThreatCaseLink>().HasIndex(x => new { x.HypothesisId, x.EntryId }).IsUnique();
        modelBuilder.Entity<ThreatCaseVerdictRevision>().HasOne<ThreatCaseEntry>()
            .WithMany().HasForeignKey(x => x.HypothesisId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ThreatCaseVerdictRevision>().Property(x => x.Rationale).HasMaxLength(2000);
        modelBuilder.Entity<ThreatWatchIdentity>().HasIndex(x => new { x.CreatedBy, x.Value }).IsUnique();
        modelBuilder.Entity<ThreatWatchIdentity>().Property(x => x.Value).HasMaxLength(320);
        modelBuilder.Entity<ThreatWatchIdentityHit>().HasIndex(x => new { x.IdentityId, x.Key }).IsUnique();
        modelBuilder.Entity<ThreatWatchIdentityHit>().HasIndex(x => new { x.Username, x.ReadAt });
        modelBuilder.Entity<ThreatWatchIdentityHit>().Property(x => x.Key).HasMaxLength(600);
        modelBuilder.Entity<ThreatIntelUserState>().HasIndex(x => x.Username).IsUnique();
        modelBuilder.Entity<SentinelDiscussion>()
            .HasOne(x => x.WikiPage)
            .WithMany()
            .HasForeignKey(x => x.WikiPageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SentinelDiscussion>().Property(x => x.AnchorText).HasMaxLength(500);
        modelBuilder.Entity<SentinelDiscussionComment>()
            .HasOne(x => x.Discussion)
            .WithMany(x => x.Comments)
            .HasForeignKey(x => x.SentinelDiscussionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SentinelDiscussionComment>()
            .HasOne(x => x.ParentComment)
            .WithMany()
            .HasForeignKey(x => x.ParentCommentId)
            .OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<SentinelDiscussionReaction>()
            .HasOne(x => x.Comment)
            .WithMany(x => x.Reactions)
            .HasForeignKey(x => x.SentinelDiscussionCommentId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SentinelDiscussion>().HasIndex(x => new { x.WikiPageId, x.ResolvedAt });
        modelBuilder.Entity<SentinelDiscussionComment>().HasIndex(x => new { x.SentinelDiscussionId, x.CreatedAt });
        modelBuilder.Entity<SentinelDiscussionComment>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<SentinelDiscussionReaction>()
            .HasIndex(x => new { x.SentinelDiscussionCommentId, x.Username, x.Emoji })
            .IsUnique();
        modelBuilder.Entity<SentinelNotification>().HasIndex(x => new { x.Username, x.ReadAt, x.CreatedAt });
        modelBuilder.Entity<SentinelPageSuggestion>().HasIndex(x => new { x.WikiPageId, x.Status });
        modelBuilder.Entity<SentinelPageSuggestion>().Property(x => x.Note).HasMaxLength(1000);
        modelBuilder.Entity<SentinelClipToken>().HasIndex(x => x.TokenHash).IsUnique();
        modelBuilder.Entity<SentinelClipToken>().HasIndex(x => x.Username);
        modelBuilder.Entity<SentinelClipToken>().Property(x => x.Name).HasMaxLength(80);
        modelBuilder.Entity<SentinelInboundEmail>().HasIndex(x => x.MessageId).IsUnique();
        modelBuilder.Entity<SentinelInboundEmail>().HasIndex(x => x.ProcessedAtUnix);
        modelBuilder.Entity<SupportInboundEmail>().HasIndex(x => x.MessageId).IsUnique();
        modelBuilder.Entity<SupportInboundEmail>().HasIndex(x => x.ProcessedAtUnix);
        // Unique per person (12-12-26): each person's types are their own.
        modelBuilder.Entity<SentinelPageType>().HasIndex(x => new { x.CreatedBy, x.NormalizedName }).IsUnique();
        modelBuilder.Entity<SentinelPageType>().Property(x => x.Name).HasMaxLength(60);
        modelBuilder.Entity<SentinelPageTypeAssignment>().HasIndex(x => new { x.WikiPageId, x.PageTypeId }).IsUnique();
        modelBuilder.Entity<SentinelPageTypeAssignment>().HasIndex(x => x.PageTypeId);
        modelBuilder.Entity<SentinelOfflinePage>().HasIndex(x => new { x.Username, x.WikiPageId }).IsUnique();
        modelBuilder.Entity<SentinelUnlockGrant>().HasIndex(x => new { x.Username, x.SessionId });
        modelBuilder.Entity<SentinelLockPin>().HasIndex(x => x.Username).IsUnique();
        // Mail: a person's mailboxes (up to MailLimits.MaxAccounts each, since 31-10-26).
        modelBuilder.Entity<MailAccount>().HasIndex(x => x.Username);
        modelBuilder.Entity<MailMessageTab>().HasIndex(x => new { x.AccountId, x.MessageKey }).IsUnique();
        modelBuilder.Entity<MailMessageTab>().HasIndex(x => new { x.Source, x.AccountId });
        modelBuilder.Entity<MailSenderTab>().HasIndex(x => new { x.AccountId, x.Sender }).IsUnique();
        modelBuilder.Entity<MailRule>().HasIndex(x => new { x.AccountId, x.Order });
        modelBuilder.Entity<MailRuleSeen>().HasIndex(x => new { x.AccountId, x.MessageKey }).IsUnique();
        modelBuilder.Entity<MailScheduledSend>().HasIndex(x => new { x.NextAttemptUnix, x.DueUnix });
        modelBuilder.Entity<MailScheduledSend>().HasIndex(x => new { x.Username, x.AccountId });
        modelBuilder.Entity<MailSnooze>().HasIndex(x => new { x.NextAttemptUnix, x.WakeUnix });
        modelBuilder.Entity<MailSnooze>().HasIndex(x => new { x.Username, x.AccountId });
        modelBuilder.Entity<SentinelPasskey>().HasIndex(x => x.CredentialId).IsUnique();
        modelBuilder.Entity<SentinelPasskey>().HasIndex(x => x.Username);
        modelBuilder.Entity<SentinelDeviceKey>().HasIndex(x => x.Username);
        // The minute sweep's "due and still waiting" query, and a page's reminder lookup.
        modelBuilder.Entity<PageReminder>().HasIndex(x => new { x.SentUnix, x.CancelledUnix, x.DueUnix });
        modelBuilder.Entity<PageReminder>().HasIndex(x => new { x.WikiPageId, x.WikiBlockId });
        modelBuilder.Entity<OverwatchCameraWatchState>().HasIndex(x => new { x.Username, x.CameraId }).IsUnique();
        modelBuilder.Entity<OverwatchIncidentSighting>().HasIndex(x => x.Key).IsUnique();
        modelBuilder.Entity<OverwatchIncidentSighting>().HasIndex(x => new { x.LastSeenUnix, x.FirstSeenUnix });
        modelBuilder.Entity<OverwatchBriefingSubscription>().HasIndex(x => x.Username).IsUnique();
        modelBuilder.Entity<OverwatchBriefingSubscription>().Property(x => x.Email).HasMaxLength(254);
        modelBuilder.Entity<WikiPage>().Property(x => x.Aliases).HasMaxLength(1000);
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.LinkedContactId);
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.LinkedBookingId);
        modelBuilder.Entity<SentinelQuestion>().HasIndex(x => new { x.NotFound, x.AskedUnix });
        modelBuilder.Entity<PageTag>().HasIndex(x => new { x.WikiPageId, x.Tag, x.IsManual }).IsUnique();
        modelBuilder.Entity<PageTag>().HasIndex(x => x.Tag);
        modelBuilder.Entity<PageTag>().Property(x => x.Tag).HasMaxLength(80);
        modelBuilder.Entity<PageView>().HasIndex(x => new { x.WikiPageId, x.ViewedUnix });
        modelBuilder.Entity<PageView>().HasIndex(x => new { x.Username, x.WikiPageId, x.ViewedUnix });
        modelBuilder.Entity<PageView>().Property(x => x.Username).HasMaxLength(100);
        modelBuilder.Entity<SentinelQuestion>().HasIndex(x => new { x.Username, x.AskedUnix });
        modelBuilder.Entity<SentinelQuestion>().Property(x => x.Question).HasMaxLength(500);
        modelBuilder.Entity<SentinelQuestion>().Property(x => x.Terms).HasMaxLength(300);
        modelBuilder.Entity<OverwatchMapNote>().HasIndex(x => x.Username);
        modelBuilder.Entity<OverwatchMapNoteMedia>().HasIndex(x => new { x.NoteId, x.Username });
        modelBuilder.Entity<OverwatchMapNoteMedia>().Property(x => x.FileName).HasMaxLength(255);
        modelBuilder.Entity<OverwatchMapNoteMedia>().Property(x => x.ContentType).HasMaxLength(100);
        modelBuilder.Entity<OverwatchMapNoteMedia>().Property(x => x.Sha256).HasMaxLength(64);
        modelBuilder.Entity<UserShortcut>().HasIndex(x => new { x.Username, x.Kind, x.Url }).IsUnique();
        modelBuilder.Entity<UserShortcut>().Property(x => x.Url).HasMaxLength(500);
        modelBuilder.Entity<UserShortcut>().Property(x => x.Title).HasMaxLength(200);
        modelBuilder.Entity<UserShortcut>().Property(x => x.Icon).HasMaxLength(60);
        modelBuilder.Entity<AdminListView>().HasIndex(x => new { x.Role, x.ListKey, x.Name }).IsUnique();
        modelBuilder.Entity<AdminListView>().Property(x => x.Role).HasMaxLength(40);
        modelBuilder.Entity<AdminListView>().Property(x => x.ListKey).HasMaxLength(80);
        modelBuilder.Entity<AdminListView>().Property(x => x.Name).HasMaxLength(80);
        modelBuilder.Entity<AdminListView>().Property(x => x.FilterJson).HasMaxLength(4000);
        modelBuilder.Entity<AdminListView>().Property(x => x.ColumnsCsv).HasMaxLength(1000);
        modelBuilder.Entity<UserPreference>().HasIndex(x => new { x.Username, x.Key }).IsUnique();
        modelBuilder.Entity<UserPreference>().Property(x => x.Username).HasMaxLength(100);
        modelBuilder.Entity<UserPreference>().Property(x => x.Key).HasMaxLength(60);
        modelBuilder.Entity<UserPreference>().Property(x => x.Value).HasMaxLength(200);
        modelBuilder.Entity<UserNotificationState>().HasIndex(x => new { x.Username, x.Kind, x.ItemId }).IsUnique();
        modelBuilder.Entity<UserNotificationState>().Property(x => x.Username).HasMaxLength(100);
        modelBuilder.Entity<UserNotificationState>().Property(x => x.Kind).HasMaxLength(40);
        modelBuilder.Entity<WebPushSubscription>().HasIndex(x => x.Endpoint).IsUnique();
        modelBuilder.Entity<WebPushSubscription>().HasIndex(x => x.Username);
        modelBuilder.Entity<WebPushSubscription>().Property(x => x.Username).HasMaxLength(100);
        modelBuilder.Entity<WebPushSubscription>().Property(x => x.Endpoint).HasMaxLength(1000);
        modelBuilder.Entity<WebPushSubscription>().Property(x => x.P256dh).HasMaxLength(100);
        modelBuilder.Entity<WebPushSubscription>().Property(x => x.Auth).HasMaxLength(40);
        modelBuilder.Entity<WebPushSubscription>().Property(x => x.Device).HasMaxLength(60);

        modelBuilder.Entity<LogIssue>().HasIndex(x => x.Fingerprint).IsUnique();
        modelBuilder.Entity<LogIssue>().HasIndex(x => x.LastSeenUnixMs);
        modelBuilder.Entity<LogIssue>().Property(x => x.Fingerprint).HasMaxLength(40);
        modelBuilder.Entity<LogIssue>().Property(x => x.Level).HasMaxLength(16);
        modelBuilder.Entity<LogIssue>().Property(x => x.Origin).HasMaxLength(16);
        modelBuilder.Entity<LogIssue>().Property(x => x.Source).HasMaxLength(200);
        modelBuilder.Entity<LogIssue>().Property(x => x.Title).HasMaxLength(500);
        modelBuilder.Entity<LogIssue>().Property(x => x.ExceptionType).HasMaxLength(200);
        modelBuilder.Entity<LogIssue>().Property(x => x.SampleStack).HasMaxLength(8000);
        modelBuilder.Entity<LogIssue>().Property(x => x.FirstRelease).HasMaxLength(40);
        modelBuilder.Entity<LogIssue>().Property(x => x.LastRelease).HasMaxLength(40);
        modelBuilder.Entity<LogIssue>().Property(x => x.Status).HasMaxLength(16);
        modelBuilder.Entity<LogIssue>().Property(x => x.StatusNote).HasMaxLength(1000);
        modelBuilder.Entity<LogOccurrence>().HasIndex(x => new { x.IssueId, x.AtUnixMs });
        modelBuilder.Entity<LogOccurrence>().HasIndex(x => x.TraceId);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.Message).HasMaxLength(2000);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.TraceId).HasMaxLength(32);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.UserName).HasMaxLength(100);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.Page).HasMaxLength(300);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.CircuitId).HasMaxLength(16);
        modelBuilder.Entity<LogOccurrence>().Property(x => x.Release).HasMaxLength(40);
        modelBuilder.Entity<WebPushKey>().Property(x => x.PublicKey).HasMaxLength(100);
        modelBuilder.Entity<WebPushKey>().Property(x => x.ProtectedPrivateKey).HasMaxLength(1000);
        modelBuilder.Entity<OverwatchMapNote>().Property(x => x.Title).HasMaxLength(80);
        modelBuilder.Entity<OverwatchMapNote>().Property(x => x.Body).HasMaxLength(2000);
        modelBuilder.Entity<OverwatchMapNote>().Property(x => x.Color).HasMaxLength(9);
        modelBuilder.Entity<OverwatchMapNote>().Property(x => x.ShareKey).HasMaxLength(64);
        modelBuilder.Entity<SentinelWorkspaceMember>().HasIndex(x => x.Username).IsUnique();
        modelBuilder.Entity<SentinelWorkspace>().Property(x => x.Name).HasMaxLength(SentinelWorkspace.MaxNameLength);
        modelBuilder.Entity<SentinelAccessRequest>().Property(x => x.Message).HasMaxLength(SentinelAccessRequest.MaxMessageLength);
        modelBuilder.Entity<SentinelAccessRequest>().HasIndex(x => new { x.TargetId, x.IsDatabase, x.Status });
        modelBuilder.Entity<SentinelAccessLogEntry>().Property(x => x.Owner).HasMaxLength(256);
        modelBuilder.Entity<SentinelAccessLogEntry>().Property(x => x.Viewer).HasMaxLength(256);
        modelBuilder.Entity<SentinelAccessLogEntry>().Property(x => x.Action).HasMaxLength(64);
        modelBuilder.Entity<SentinelAccessLogEntry>().Property(x => x.Title).HasMaxLength(SentinelAccessLogEntry.MaxTitleLength);
        modelBuilder.Entity<SentinelAccessLogEntry>().HasIndex(x => x.Owner);
        modelBuilder.Entity<SentinelAccessLogEntry>().HasIndex(x => new { x.TargetId, x.IsDatabase });
        modelBuilder.Entity<SentinelWorkspace>().HasIndex(x => new { x.OwnerUsername, x.IsPersonal });
        modelBuilder.Entity<SentinelWorkspaceMembership>().HasIndex(x => new { x.WorkspaceId, x.Username }).IsUnique();
        modelBuilder.Entity<SentinelWorkspaceMembership>().HasIndex(x => x.Username);
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.WorkspaceId);
        modelBuilder.Entity<WikiDatabase>().HasIndex(x => x.WorkspaceId);
        modelBuilder.Entity<SentinelResourcePermission>()
            .HasIndex(x => new { x.TargetId, x.IsDatabase, x.Username })
            .IsUnique();
        modelBuilder.Entity<SentinelPublicShare>().HasIndex(x => x.TokenHash).IsUnique();
        modelBuilder.Entity<SentinelPublicShare>().Property(x => x.SiteTitle).HasMaxLength(GwsBusinessSuite.Application.Wiki.SentinelPublishedSite.MaxSiteTitleLength);
        modelBuilder.Entity<SentinelPublicShare>().HasIndex(x => new { x.TargetId, x.IsDatabase, x.RevokedAt });
        modelBuilder.Entity<ClientPortalLoginToken>().HasIndex(x => x.TokenHash).IsUnique();
        modelBuilder.Entity<ClientPortalLoginToken>().HasIndex(x => new { x.ContactId, x.ExpiresAt });
        modelBuilder.Entity<SentinelPresenceLease>().HasIndex(x => new { x.WikiPageId, x.LastSeenAtUnixSeconds });
        modelBuilder.Entity<SentinelPresenceLease>().HasIndex(x => x.LastSeenAtUnixSeconds);
        modelBuilder.Entity<SentinelAiRun>().HasIndex(x => new { x.ConversationId, x.CreatedAt });
        modelBuilder.Entity<SentinelAiRun>().HasIndex(x => new { x.WikiPageId, x.CreatedAt });
        modelBuilder.Entity<SentinelAiRun>().HasIndex(x => new { x.Status, x.CreatedAt });
        modelBuilder.Entity<SentinelAgentAction>().HasIndex(x => new { x.ConversationId, x.CreatedAt });
        modelBuilder.Entity<SentinelAgentAction>().HasIndex(x => new { x.CreatedBy, x.CreatedAt });
        modelBuilder.Entity<SentinelAgentMemory>().HasIndex(x => x.CreatedBy);
        modelBuilder.Entity<WikiDatabaseProperty>()
            .HasOne(x => x.WikiDatabase)
            .WithMany(x => x.Properties)
            .HasForeignKey(x => x.WikiDatabaseId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRow>()
            .HasOne(x => x.WikiDatabase)
            .WithMany(x => x.Rows)
            .HasForeignKey(x => x.WikiDatabaseId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRow>()
            .HasOne<WikiDatabaseRow>()
            .WithMany()
            .HasForeignKey(x => x.ParentRowId)
            .OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<WikiDatabaseRow>()
            .Property(x => x.BlocksJson)
            .HasDefaultValue("[]");
        modelBuilder.Entity<WikiDatabaseRowTemplate>()
            .HasOne(x => x.WikiDatabase)
            .WithMany(x => x.RowTemplates)
            .HasForeignKey(x => x.WikiDatabaseId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRowTemplate>()
            .HasIndex(x => new { x.WikiDatabaseId, x.NormalizedName })
            .IsUnique();
        modelBuilder.Entity<WikiDatabaseRowTemplate>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<WikiDatabaseRowTemplate>().Property(x => x.NormalizedName).HasMaxLength(120);
        modelBuilder.Entity<WikiDatabaseRowRecurrence>()
            .HasOne(x => x.WikiDatabase)
            .WithMany(x => x.RowRecurrences)
            .HasForeignKey(x => x.WikiDatabaseId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRowRecurrence>()
            .HasOne(x => x.WikiDatabaseRowTemplate)
            .WithMany()
            .HasForeignKey(x => x.WikiDatabaseRowTemplateId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRowRecurrence>().HasIndex(x => x.NextRunAtUnixSeconds);
        modelBuilder.Entity<WikiDatabaseView>()
            .HasOne(x => x.WikiDatabase)
            .WithMany(x => x.Views)
            .HasForeignKey(x => x.WikiDatabaseId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRowRevision>()
            .HasOne(x => x.WikiDatabaseRow)
            .WithMany(x => x.Revisions)
            .HasForeignKey(x => x.WikiDatabaseRowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WikiDatabaseRowRevision>().HasIndex(x => new { x.WikiDatabaseRowId, x.RevisionNumber }).IsUnique();
        modelBuilder.Entity<WikiDatabaseProperty>().HasIndex(x => new { x.WikiDatabaseId, x.SortOrder });
        modelBuilder.Entity<WikiDatabaseRow>().HasIndex(x => new { x.WikiDatabaseId, x.SortOrder });
        modelBuilder.Entity<WikiDatabaseView>().HasIndex(x => new { x.WikiDatabaseId, x.SortOrder });
        modelBuilder.Entity<WikiDatabaseView>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<WikiDatabaseViewPersonalization>()
            .HasIndex(x => new { x.WikiDatabaseViewId, x.Username })
            .IsUnique();
        // Non-unique: manually authored pages/databases/rows/properties have a null NotionId.
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<WikiDatabase>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<WikiDatabaseRow>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<WikiDatabaseProperty>().HasIndex(x => x.NotionId);
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.TrashedAt);
        modelBuilder.Entity<WikiPage>().HasIndex(x => x.SystemKey).IsUnique();
        modelBuilder.Entity<WikiDatabase>().HasIndex(x => x.TrashedAt);
        modelBuilder.Entity<WikiDatabaseRow>().HasIndex(x => x.TrashedAt);
        modelBuilder.Entity<TimeEntry>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Description).HasMaxLength(500);
            entity.HasIndex(x => new { x.ContactId, x.InvoiceId });
            entity.HasIndex(x => new { x.Username, x.StartedAtUnixSeconds });
        });
        modelBuilder.Entity<CmsSite>().HasIndex(x => x.Slug).IsUnique();
        // Slugs are unique per parent, not per site — /services/pricing and
        // /products/pricing can coexist since their full paths differ.
        modelBuilder.Entity<CmsPage>().HasIndex(x => new { x.SiteId, x.ParentPageId, x.Slug }).IsUnique();
        // Header/footer regions are edited like pages but must never appear as one (lists, public
        // routing, search, SEO, API). Code that needs them uses IgnoreQueryFilters explicitly.
        modelBuilder.Entity<CmsPage>().HasQueryFilter(x => x.Region == null);
        modelBuilder.Entity<CmsPage>().Property(x => x.Region).HasMaxLength(16);
        modelBuilder.Entity<CmsPage>().HasIndex(x => new { x.SiteId, x.Region });
        modelBuilder.Entity<CmsPage>().HasIndex(x => x.CategoryId);
        modelBuilder.Entity<CmsPage>()
            .HasOne<CmsPageCategory>()
            .WithMany()
            .HasForeignKey(x => x.CategoryId)
            .OnDelete(DeleteBehavior.SetNull);
        // CmsPage/CmsPageCategory/GlobalBlock.SiteId had no FK to CmsSite at all - deleting a
        // site orphaned its entire page tree, categories, and global blocks with no DB-level
        // integrity or cascade path. Cascade matches how deleting a site is actually meant to
        // work (it takes its whole tree with it), not a soft "leave the orphans behind" default.
        modelBuilder.Entity<CmsPage>()
            .HasOne<CmsSite>()
            .WithMany()
            .HasForeignKey(x => x.SiteId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<CmsPageCategory>().HasIndex(x => new { x.SiteId, x.Slug }).IsUnique();
        modelBuilder.Entity<CmsPageCategory>()
            .HasOne<CmsSite>()
            .WithMany()
            .HasForeignKey(x => x.SiteId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<GlobalBlock>().HasIndex(x => new { x.SiteId, x.Kind, x.Name });
        modelBuilder.Entity<GlobalBlock>()
            .HasOne<CmsSite>()
            .WithMany()
            .HasForeignKey(x => x.SiteId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<FormSubmission>().HasIndex(x => new { x.PageId, x.CreatedAt });
        // FormSubmission.PageId had no FK - CmsBuilderService.DeletePageAsync/DeleteSiteAsync
        // already clean submissions up manually before removing the page, so orphan risk is
        // low today, but a real FK is defense-in-depth against any other/future deletion path
        // (a raw admin script, a different caller) that forgets to do the same.
        modelBuilder.Entity<FormSubmission>()
            .HasOne<CmsPage>()
            .WithMany()
            .HasForeignKey(x => x.PageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Comment>().HasIndex(x => new { x.ArticleId, x.Status });
        modelBuilder.Entity<Comment>()
            .HasOne<Comment>()
            .WithMany()
            .HasForeignKey(x => x.ParentCommentId)
            .OnDelete(DeleteBehavior.SetNull);
        // Comment.ArticleId had no FK to Article - deleting an article orphaned its comments
        // with no cascade or DB-level integrity.
        modelBuilder.Entity<Comment>()
            .HasOne<Article>()
            .WithMany()
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<DockerHealthAlert>().HasIndex(x => new { x.ContainerName, x.IsRead });
        modelBuilder.Entity<DockerActionLog>().HasIndex(x => new { x.ContainerName, x.CreatedAt });
        modelBuilder.Entity<CmsPageRevision>().HasIndex(x => new { x.PageId, x.RevisionNumber }).IsUnique();
        // CmsPageRevision.PageId had no FK to CmsPage - deleting a page orphaned its revision
        // history with no cascade or DB-level integrity.
        modelBuilder.Entity<CmsPageRevision>()
            .HasOne<CmsPage>()
            .WithMany()
            .HasForeignKey(x => x.PageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleRevision>().HasIndex(x => new { x.ArticleId, x.RevisionNumber }).IsUnique();
        modelBuilder.Entity<ArticleRevision>()
            .HasOne<Article>()
            .WithMany()
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MediaAsset>(entity =>
        {
            entity.Property(x => x.Folder).HasMaxLength(160).HasDefaultValue(string.Empty);
            entity.Property(x => x.Tags).HasMaxLength(500).HasDefaultValue(string.Empty);
            entity.Property(x => x.FocalPointX).HasDefaultValue(0.5);
            entity.Property(x => x.FocalPointY).HasDefaultValue(0.5);
            entity.HasIndex(x => x.Folder);
        });
        modelBuilder.Entity<SeoArticleDraft>().HasIndex(x => x.Status);
        modelBuilder.Entity<SeoArticleSeries>().HasIndex(x => x.Title);
        modelBuilder.Entity<ContentStudioJob>().HasIndex(x => x.Status);
        modelBuilder.Entity<ContentStudioJob>().HasIndex(x => x.SeriesId);
        modelBuilder.Entity<ContentStudioModelOutcome>().HasIndex(x => x.DraftId);
        modelBuilder.Entity<ContentStudioModelOutcome>().HasIndex(x => x.ModelName);
        modelBuilder.Entity<ContentStudioEditorialMemory>().HasIndex(x => new { x.Kind, x.IsActive });
        modelBuilder.Entity<ContentStudioEditorialMemory>().HasIndex(x => x.SourceDraftId);
        modelBuilder.Entity<SeoArticleDraft>()
            .HasOne(x => x.Series)
            .WithMany(x => x.Drafts)
            .HasForeignKey(x => x.SeriesId)
            .OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<SeoArticleDraft>()
            .HasIndex(x => new { x.SeriesId, x.SeriesOrder })
            .IsUnique();
        modelBuilder.Entity<SeoArticleAffiliatePlacement>()
            .HasOne(x => x.Draft)
            .WithMany(x => x.AffiliatePlacements)
            .HasForeignKey(x => x.SeoArticleDraftId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SeoArticleAffiliatePlacement>().HasIndex(x => new { x.SeoArticleDraftId, x.SortOrder });
        modelBuilder.Entity<SeoArticleAffiliateInteraction>().HasIndex(x => new { x.AdvertiserId, x.EventType });
        modelBuilder.Entity<SeoArticleAffiliateInteraction>().HasIndex(x => new { x.SeoArticleDraftId, x.SlotToken, x.CreatedAt });
        modelBuilder.Entity<SeoArticleWorkflowEvent>()
            .HasOne(x => x.Draft)
            .WithMany(x => x.WorkflowEvents)
            .HasForeignKey(x => x.SeoArticleDraftId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SeoArticleWorkflowEvent>().HasIndex(x => new { x.SeoArticleDraftId, x.CreatedAt });
        modelBuilder.Entity<SeoArticleDraftRevision>()
            .HasOne(x => x.Draft)
            .WithMany(x => x.Revisions)
            .HasForeignKey(x => x.SeoArticleDraftId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SeoArticleDraftRevision>()
            .HasIndex(x => new { x.SeoArticleDraftId, x.VersionNumber })
            .IsUnique();

        modelBuilder.Entity<Article>().HasIndex(x => x.Slug).IsUnique();
        modelBuilder.Entity<Article>().HasIndex(x => x.Status);
        modelBuilder.Entity<Article>().HasIndex(x => x.PublishedAt);
        modelBuilder.Entity<Article>().HasIndex(x => new { x.Status, x.PublishedAtUnixSeconds });
        modelBuilder.Entity<Article>().HasIndex(x => x.CategoryId);
        modelBuilder.Entity<Article>()
            .HasOne<ArticleCategory>()
            .WithMany()
            .HasForeignKey(x => x.CategoryId)
            .OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<ArticleCategory>().HasIndex(x => x.Slug).IsUnique();
        modelBuilder.Entity<ArticleAffiliatePlacement>()
            .HasOne(x => x.Article)
            .WithMany(x => x.AffiliatePlacements)
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAffiliatePlacement>().HasIndex(x => new { x.ArticleId, x.SortOrder });

        modelBuilder.Entity<ArticleAffiliateRotation>()
            .HasOne(x => x.Article)
            .WithMany()
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAffiliateRotation>()
            .HasIndex(x => new { x.ArticleId, x.EndedAtUnixSeconds, x.ExpiresAtUnixSeconds });
        modelBuilder.Entity<ArticleAffiliateRotation>()
            .HasIndex(x => new { x.AffiliateOfferId, x.StartsAtUnixSeconds });

        modelBuilder.Entity<ArticleAffiliateSuggestion>()
            .HasOne(x => x.Article)
            .WithMany()
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAffiliateSuggestion>().HasIndex(x => new { x.ArticleId, x.Status });

        modelBuilder.Entity<ArticleAffiliateClick>()
            .HasOne<Article>()
            .WithMany()
            .HasForeignKey(x => x.ArticleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ArticleAffiliateClick>().HasIndex(x => new { x.PlacementId, x.CreatedAt });
        modelBuilder.Entity<ArticleAffiliateClick>().HasIndex(x => new { x.AdvertiserId, x.CreatedAt });
        // Backs AffiliateAnalyticsService.GetDashboardAsync's bounded recent-window query -
        // see CreatedAtUnixSeconds's own comment on ArticleAffiliateClick.
        modelBuilder.Entity<ArticleAffiliateClick>().HasIndex(x => x.CreatedAtUnixSeconds);

        modelBuilder.Entity<CjCommissionRecord>().HasIndex(x => x.ExternalId).IsUnique();
        modelBuilder.Entity<CjCommissionRecord>().HasIndex(x => x.AdvertiserId);
        modelBuilder.Entity<CjCommissionRecord>().HasIndex(x => x.CreatedAtUnixSeconds);

        modelBuilder.Entity<WebAnalyticsEvent>().HasIndex(x => new { x.OccurredAtUnixSeconds, x.EventName });
        modelBuilder.Entity<WebAnalyticsEvent>().HasIndex(x => new { x.SessionKey, x.OccurredAtUnixSeconds });
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.EventName).HasMaxLength(64);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.VisitorKey).HasMaxLength(64);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.SessionKey).HasMaxLength(64);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.Path).HasMaxLength(500);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.ReferrerHost).HasMaxLength(160);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.CountryCode).HasMaxLength(8);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.CountryName).HasMaxLength(100);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.RegionCode).HasMaxLength(16);
        modelBuilder.Entity<WebAnalyticsEvent>().Property(x => x.RegionName).HasMaxLength(120);

        modelBuilder.Entity<BusinessIntelligenceWidget>()
            .HasIndex(x => new { x.OwnerUsername, x.SortOrder });
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.OwnerUsername).HasMaxLength(256);
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.Title).HasMaxLength(120);
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.QueryShape).HasMaxLength(40);
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.Metric).HasMaxLength(40);
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.Dimension).HasMaxLength(40);
        modelBuilder.Entity<BusinessIntelligenceWidget>().Property(x => x.Visualization).HasMaxLength(20);
        modelBuilder.Entity<BiReportSubscription>().HasIndex(x => x.OwnerUsername).IsUnique();
        modelBuilder.Entity<BiReportSubscription>().Property(x => x.OwnerUsername).HasMaxLength(256);
        modelBuilder.Entity<BiReportSubscription>().Property(x => x.Recipient).HasMaxLength(320);
        modelBuilder.Entity<MindMap>()
            .HasIndex(x => new { x.OwnerUsername, x.SortOrder });
        modelBuilder.Entity<MindMap>().Property(x => x.OwnerUsername).HasMaxLength(256);
        modelBuilder.Entity<MindMap>().Property(x => x.Title).HasMaxLength(120);
        ConfigureRewire(modelBuilder);
        modelBuilder.Entity<AnalyticsGoal>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<AnalyticsGoal>().HasIndex(x => new { x.IsActive, x.MatchType });
        modelBuilder.Entity<AnalyticsGoal>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<AnalyticsGoal>().Property(x => x.MatchType).HasMaxLength(24);
        modelBuilder.Entity<AnalyticsGoal>().Property(x => x.MatchValue).HasMaxLength(500);
        modelBuilder.Entity<AnalyticsFunnel>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<AnalyticsFunnel>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<AnalyticsFunnelStep>()
            .HasOne(x => x.AnalyticsFunnel)
            .WithMany(x => x.Steps)
            .HasForeignKey(x => x.AnalyticsFunnelId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AnalyticsFunnelStep>()
            .HasIndex(x => new { x.AnalyticsFunnelId, x.SortOrder })
            .IsUnique();
        modelBuilder.Entity<AnalyticsFunnelStep>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<AnalyticsFunnelStep>().Property(x => x.MatchType).HasMaxLength(24);
        modelBuilder.Entity<AnalyticsFunnelStep>().Property(x => x.MatchValue).HasMaxLength(500);
        modelBuilder.Entity<AnalyticsSegment>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<AnalyticsSegment>().Property(x => x.Name).HasMaxLength(120);
        modelBuilder.Entity<AnalyticsSegmentRule>()
            .HasOne(x => x.AnalyticsSegment)
            .WithMany(x => x.Rules)
            .HasForeignKey(x => x.AnalyticsSegmentId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AnalyticsSegmentRule>()
            .HasIndex(x => new { x.AnalyticsSegmentId, x.SortOrder })
            .IsUnique();
        modelBuilder.Entity<AnalyticsSegmentRule>().Property(x => x.Dimension).HasMaxLength(24);
        modelBuilder.Entity<AnalyticsSegmentRule>().Property(x => x.Operator).HasMaxLength(24);
        modelBuilder.Entity<AnalyticsSegmentRule>().Property(x => x.Value).HasMaxLength(500);
        modelBuilder.Entity<AnalyticsAnnotation>().HasIndex(x => x.OccurredOnUnixSeconds);
        modelBuilder.Entity<AnalyticsAnnotation>().Property(x => x.Note).HasMaxLength(500);
        modelBuilder.Entity<AnalyticsReportSchedule>().HasIndex(x => new { x.IsActive, x.NextRunAtUnixSeconds });
        modelBuilder.Entity<AnalyticsReportSchedule>().Property(x => x.Name).HasMaxLength(100);
        modelBuilder.Entity<AnalyticsReportSchedule>().Property(x => x.RecipientEmail).HasMaxLength(320);
        modelBuilder.Entity<AnalyticsReportSchedule>().Property(x => x.Frequency).HasMaxLength(16);
        modelBuilder.Entity<AnalyticsReportSchedule>().Property(x => x.LastStatus).HasMaxLength(16);
        modelBuilder.Entity<AnalyticsReportSchedule>().Property(x => x.LastError).HasMaxLength(500);
        modelBuilder.Entity<SocialAccount>().HasIndex(x => new { x.Network, x.ExternalAccountId }).IsUnique();
        modelBuilder.Entity<SocialAccount>().Property(x => x.Network).HasMaxLength(24);
        modelBuilder.Entity<SocialPost>().HasIndex(x => new { x.Status, x.ScheduledFor });
        modelBuilder.Entity<SocialPostTarget>()
            .HasOne(x => x.SocialPost)
            .WithMany(x => x.Targets)
            .HasForeignKey(x => x.SocialPostId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SocialPostTarget>()
            .HasOne(x => x.SocialAccount)
            .WithMany()
            .HasForeignKey(x => x.SocialAccountId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<SocialPostTarget>()
            .HasIndex(x => new { x.SocialPostId, x.SocialAccountId })
            .IsUnique();
        modelBuilder.Entity<SocialPostAlert>().HasIndex(x => x.IsRead);

        modelBuilder.Entity<AppUser>().HasIndex(x => x.Username).IsUnique();
        modelBuilder.Entity<AppUser>().HasIndex(x => x.Role);
        modelBuilder.Entity<AppUser>().HasIndex(x => x.PasswordSetupTokenHash);
        modelBuilder.Entity<AppUser>().Property(x => x.Email).HasMaxLength(320);
        modelBuilder.Entity<AppUserDevice>().HasIndex(x => new { x.AppUserId, x.DeviceHash }).IsUnique();
        modelBuilder.Entity<AppUserDevice>().Property(x => x.DeviceHash).HasMaxLength(64);
        modelBuilder.Entity<AppUserDevice>().Property(x => x.Label).HasMaxLength(120);
        modelBuilder.Entity<DeveloperApiKey>().HasIndex(x => x.KeyPrefix).IsUnique();
        modelBuilder.Entity<DeveloperApiKey>().HasIndex(x => x.RevokedAt);
        modelBuilder.Entity<DeveloperApiKey>().Property(x => x.Name).HasMaxLength(100);
        modelBuilder.Entity<DeveloperApiKey>().Property(x => x.KeyPrefix).HasMaxLength(32);
        modelBuilder.Entity<DeveloperApiKey>().Property(x => x.KeyHash).HasMaxLength(64);
        modelBuilder.Entity<DeveloperApiKey>().Property(x => x.ScopesCsv).HasMaxLength(512);
        modelBuilder.Entity<SemanticSearchDocument>().HasIndex(x => new { x.SourceType, x.SourceId }).IsUnique();
        modelBuilder.Entity<SemanticSearchDocument>().HasIndex(x => new { x.EmbeddingModel, x.Dimensions });
        modelBuilder.Entity<SemanticSearchDocument>().HasIndex(x => x.ParentId);
        modelBuilder.Entity<SemanticSearchDocument>().Property(x => x.SourceType).HasMaxLength(40);
        modelBuilder.Entity<SemanticSearchDocument>().Property(x => x.Title).HasMaxLength(300);
        modelBuilder.Entity<SemanticSearchDocument>().Property(x => x.ContentHash).HasMaxLength(64);
        modelBuilder.Entity<SemanticSearchDocument>().Property(x => x.EmbeddingModel).HasMaxLength(100);

        modelBuilder.Entity<SecurityAuditEvent>().HasIndex(x => x.OccurredAtUnixSeconds);
        modelBuilder.Entity<SecurityAuditEvent>().HasIndex(x => new { x.Category, x.OccurredAtUnixSeconds });
        modelBuilder.Entity<SecurityAuditEvent>().HasIndex(x => new { x.ActorUsername, x.OccurredAtUnixSeconds });
        modelBuilder.Entity<SecurityAuditEvent>().HasIndex(x => x.EventHash).IsUnique();
        modelBuilder.Entity<SecurityAuditEvent>().HasIndex(x => x.ChainSequence).IsUnique();
        modelBuilder.Entity<SecurityAuditEvent>().Property(x => x.DetailsJson).HasDefaultValue("{}");
        modelBuilder.Entity<PrivacyRetentionPolicy>().HasIndex(x => x.DataCategory).IsUnique();
        modelBuilder.Entity<PrivacyRequest>().HasIndex(x => x.RequestNumber).IsUnique();
        modelBuilder.Entity<PrivacyRequest>().HasIndex(x => new { x.Status, x.DueAt });
        modelBuilder.Entity<SecurityIncident>().HasIndex(x => x.IncidentNumber).IsUnique();
        modelBuilder.Entity<SecurityIncident>().HasIndex(x => new { x.Status, x.RegulatorNotificationDueAt });
        modelBuilder.Entity<SecurityIncidentUpdate>()
            .HasOne(x => x.Incident).WithMany().HasForeignKey(x => x.SecurityIncidentId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SecurityIncidentUpdate>().HasIndex(x => new { x.SecurityIncidentId, x.CreatedAt });

        modelBuilder.Entity<NewsItem>().HasIndex(x => new { x.TopicId, x.FetchedAtUnixSeconds });
        modelBuilder.Entity<NewsItem>().HasIndex(x => x.PublishedAtUnixSeconds);
        modelBuilder.Entity<NewsItem>().HasIndex(x => x.Url);
        modelBuilder.Entity<SentinelCommandDefinition>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Name).HasMaxLength(30);
            entity.Property(x => x.Description).HasMaxLength(200);
            entity.Property(x => x.Instructions).HasMaxLength(4000);
            entity.Property(x => x.Areas).HasMaxLength(500);
            entity.HasIndex(x => new { x.OwnerUsername, x.Name }).IsUnique();
        });

        modelBuilder.Entity<SentinelAgentPreference>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.HasIndex(x => x.OwnerUsername).IsUnique();
        });
        modelBuilder.Entity<SentinelRoutine>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Command).HasMaxLength(500);
            entity.Property(x => x.LastOutcome).HasMaxLength(300);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelRoutingScore>(entity => entity.Property(x => x.Model).HasMaxLength(200));
        modelBuilder.Entity<SentinelRepoIndexEntry>(entity =>
        {
            entity.Property(x => x.RelativePath).HasMaxLength(500);
            entity.Property(x => x.ContentSha256).HasMaxLength(64);
            entity.HasIndex(x => x.RelativePath).IsUnique();
        });
        modelBuilder.Entity<SentinelEvaluationRun>(entity =>
        {
            entity.Property(x => x.SuiteVersion).HasMaxLength(40);
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.HasIndex(x => x.RunAtUnixSeconds);
        });
        modelBuilder.Entity<AnalyticsExclusionRule>(entity =>
        {
            entity.Property(x => x.RuleType).HasMaxLength(40);
            entity.Property(x => x.Pattern).HasMaxLength(240);
            entity.Property(x => x.Reason).HasMaxLength(300);
            entity.HasIndex(x => new { x.RuleType, x.Pattern });
        });
        modelBuilder.Entity<AnalyticsExclusionLog>(entity =>
        {
            entity.Property(x => x.RuleType).HasMaxLength(40);
            entity.Property(x => x.MatchedPattern).HasMaxLength(240);
            entity.Property(x => x.EventName).HasMaxLength(80);
            entity.Property(x => x.Path).HasMaxLength(300);
            entity.Property(x => x.ReferrerHost).HasMaxLength(160);
            entity.HasIndex(x => x.OccurredAtUnixSeconds);
        });
        modelBuilder.Entity<AnalyticsAttributionRecord>(entity =>
        {
            entity.Property(x => x.SourcePlatform).HasMaxLength(40);
            entity.Property(x => x.CampaignOrQuery).HasMaxLength(240);
            entity.Property(x => x.LandingPath).HasMaxLength(300);
            entity.HasIndex(x => new { x.Date, x.SourcePlatform });
        });
        modelBuilder.Entity<AnalyticsDailyRollup>(entity =>
        {
            entity.Property(x => x.Path).HasMaxLength(300);
            entity.Property(x => x.Source).HasMaxLength(120);
            entity.HasIndex(x => new { x.Date, x.Path, x.Source }).IsUnique();
        });
        modelBuilder.Entity<SocialCampaignTemplate>(entity =>
        {
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Category).HasMaxLength(60);
            entity.Property(x => x.DefaultSourceUrl).HasMaxLength(500);
            entity.Property(x => x.DefaultUtmCampaign).HasMaxLength(120);
            entity.Property(x => x.DefaultNetworksCsv).HasMaxLength(80);
        });
        modelBuilder.Entity<SocialInboxItem>(entity =>
        {
            entity.Property(x => x.Network).HasMaxLength(40);
            entity.Property(x => x.ExternalItemId).HasMaxLength(160);
            entity.Property(x => x.AuthorName).HasMaxLength(160);
            entity.Property(x => x.Status).HasMaxLength(40);
            entity.HasIndex(x => new { x.Status, x.ReceivedAtUnixSeconds });
        });
        modelBuilder.Entity<SentinelMiss>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Question).HasMaxLength(500);
            entity.Property(x => x.Answer).HasMaxLength(500);
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.Kind).HasMaxLength(30);
            entity.Property(x => x.ExpectedArea).HasMaxLength(60);
            entity.Property(x => x.ExpectedNote).HasMaxLength(500);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelStandingQuestion>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Question).HasMaxLength(300);
            entity.Property(x => x.LastWhy).HasMaxLength(300);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelEvent>(entity =>
        {
            entity.Property(x => x.Kind).HasMaxLength(60);
            entity.Property(x => x.DedupeKey).HasMaxLength(200);
            entity.Property(x => x.Audience).HasMaxLength(256);
            entity.Property(x => x.Title).HasMaxLength(300);
            entity.Property(x => x.Detail).HasMaxLength(1000);
            entity.Property(x => x.Link).HasMaxLength(500);
            entity.HasIndex(x => x.DedupeKey).IsUnique();
            entity.HasIndex(x => x.AtUnixMs);
        });
        modelBuilder.Entity<SentinelEventRule>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.EventKind).HasMaxLength(60);
            entity.Property(x => x.Words).HasMaxLength(200);
            entity.Property(x => x.Instruction).HasMaxLength(1000);
            entity.Property(x => x.LastOutcome).HasMaxLength(300);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelCommitment>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.What).HasMaxLength(300);
            entity.Property(x => x.Who).HasMaxLength(200);
            entity.Property(x => x.Direction).HasMaxLength(10);
            entity.Property(x => x.Status).HasMaxLength(10);
            entity.Property(x => x.SourceKind).HasMaxLength(10);
            entity.Property(x => x.SourceRef).HasMaxLength(300);
            entity.Property(x => x.SourceTitle).HasMaxLength(300);
            entity.Property(x => x.SourceLink).HasMaxLength(500);
            entity.Property(x => x.Quote).HasMaxLength(500);
            entity.Property(x => x.Key).HasMaxLength(800);
            entity.HasIndex(x => new { x.OwnerUsername, x.Status });
            entity.HasIndex(x => new { x.OwnerUsername, x.Key });
        });
        modelBuilder.Entity<AiModelChange>(entity =>
        {
            entity.Property(x => x.Machine).HasMaxLength(20);
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.Change).HasMaxLength(20);
            entity.Property(x => x.Detail).HasMaxLength(500);
            entity.HasIndex(x => x.AtUnixMs);
        });
        modelBuilder.Entity<SentinelReplayScore>(entity =>
        {
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.Machine).HasMaxLength(20);
            entity.Property(x => x.Trigger).HasMaxLength(300);
            entity.HasIndex(x => new { x.Model, x.RunAtUnixMs });
        });
        modelBuilder.Entity<SentinelDecision>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Deck).HasMaxLength(10);
            entity.Property(x => x.Kind).HasMaxLength(40);
            entity.Property(x => x.Title).HasMaxLength(300);
            entity.Property(x => x.Evidence).HasMaxLength(4000);
            entity.Property(x => x.Draft).HasMaxLength(8000);
            entity.Property(x => x.Tool).HasMaxLength(100);
            entity.Property(x => x.ArgumentsJson).HasMaxLength(8000);
            entity.Property(x => x.Link).HasMaxLength(500);
            entity.Property(x => x.DedupeKey).HasMaxLength(300);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.Outcome).HasMaxLength(500);
            entity.Property(x => x.SecondOpinion).HasMaxLength(1000);
            entity.HasIndex(x => new { x.OwnerUsername, x.Status });
            entity.HasIndex(x => new { x.OwnerUsername, x.DedupeKey }).IsUnique();
        });
        modelBuilder.Entity<SentinelTrust>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.ActionKind).HasMaxLength(100);
            entity.Property(x => x.LastReason).HasMaxLength(300);
            entity.HasIndex(x => new { x.OwnerUsername, x.ActionKind }).IsUnique();
        });
        modelBuilder.Entity<SentinelMission>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Goal).HasMaxLength(300);
            entity.Property(x => x.Measure).HasMaxLength(60);
            entity.Property(x => x.Plan).HasMaxLength(4000);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelMissionReading>(entity =>
        {
            entity.Property(x => x.Note).HasMaxLength(500);
            entity.HasIndex(x => new { x.MissionId, x.AtUnixMs });
        });
        modelBuilder.Entity<SentinelLesson>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Source).HasMaxLength(40);
            entity.Property(x => x.Lesson).HasMaxLength(500);
            entity.Property(x => x.Example).HasMaxLength(1000);
            entity.HasIndex(x => new { x.OwnerUsername, x.Folded });
        });
        modelBuilder.Entity<SentinelPlaybook>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Text).HasMaxLength(4000);
            entity.Property(x => x.Note).HasMaxLength(500);
            entity.HasIndex(x => new { x.OwnerUsername, x.IsCurrent });
        });
        modelBuilder.Entity<SentinelRehearsal>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.Summary).HasMaxLength(500);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.Problem).HasMaxLength(1000);
            entity.HasIndex(x => x.OwnerUsername);
        });
        modelBuilder.Entity<SentinelCommitmentScan>(entity =>
        {
            entity.Property(x => x.OwnerUsername).HasMaxLength(256);
            entity.Property(x => x.SourceRef).HasMaxLength(300);
            entity.HasIndex(x => new { x.OwnerUsername, x.SourceRef }).IsUnique();
        });
        modelBuilder.Entity<LocalEvent>(entity =>
        {
            entity.Property(x => x.Source).HasMaxLength(100);
            entity.Property(x => x.SourceKey).HasMaxLength(400);
            entity.Property(x => x.Title).HasMaxLength(300);
            entity.Property(x => x.Url).HasMaxLength(1000);
            entity.Property(x => x.Location).HasMaxLength(300);
            entity.Property(x => x.City).HasMaxLength(60);
            entity.Property(x => x.Kind).HasMaxLength(30);
            entity.Property(x => x.Summary).HasMaxLength(600);
            entity.Property(x => x.ImageUrl).HasMaxLength(1000);
            entity.HasIndex(x => new { x.Source, x.SourceKey }).IsUnique();
            entity.HasIndex(x => x.StartAtUnixSeconds);
            entity.HasIndex(x => x.EndAtUnixSeconds);
        });

        modelBuilder.Entity<PodcastShow>().HasIndex(x => x.Category);
        modelBuilder.Entity<PodcastShow>().HasIndex(x => x.ItunesId);
        modelBuilder.Entity<PodcastShow>().HasIndex(x => x.FeedUrl);
        modelBuilder.Entity<PodcastEpisode>()
            .HasOne<PodcastShow>()
            .WithMany()
            .HasForeignKey(x => x.PodcastShowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PodcastEpisode>().HasIndex(x => new { x.PodcastShowId, x.PublishedAt });
        modelBuilder.Entity<PodcastEpisode>().HasIndex(x => new { x.PodcastShowId, x.ExternalId });

        modelBuilder.Entity<CmsKnowledgeSource>().HasIndex(x => x.Key).IsUnique();
        modelBuilder.Entity<CmsKnowledgeEntry>().HasIndex(x => x.SourceId);
        SeedCmsKnowledge(modelBuilder);

        // Workstream E (community/intranet) - AppUserId/DepartmentId/ThreadId/LeadUsername are
        // all loose references (see CommunityEntities.cs's own doc comment), so no
        // HasOne/HasForeignKey/OnDelete configuration here, only indexes.
        modelBuilder.Entity<MemberProfile>().HasIndex(x => x.AppUserId).IsUnique();
        modelBuilder.Entity<MemberProfile>().HasIndex(x => x.DepartmentId);
        modelBuilder.Entity<DepartmentMembership>().HasIndex(x => new { x.DepartmentId, x.AppUserId }).IsUnique();
        modelBuilder.Entity<DepartmentMembership>().HasIndex(x => x.AppUserId);
        modelBuilder.Entity<Department>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<ActivityEvent>().HasIndex(x => x.CreatedAt);
        modelBuilder.Entity<ChatThreadParticipant>().HasIndex(x => new { x.ThreadId, x.Username }).IsUnique();
        modelBuilder.Entity<ChatThreadParticipant>().HasIndex(x => x.Username);
        modelBuilder.Entity<ChatMessage>().HasIndex(x => new { x.ThreadId, x.CreatedAt });
        modelBuilder.Entity<ChatMessageAttachment>().HasIndex(x => x.MessageId);

        modelBuilder.Entity<AppGenerationRequest>().HasIndex(x => x.Status);
        modelBuilder.Entity<AppGenerationRequest>().HasIndex(x => x.TargetSiteId);
        // AppGenerationRequest.TargetSiteId had no FK, and unlike FormSubmission above,
        // CmsBuilderService.DeleteSiteAsync doesn't clean these up at all - deleting the
        // generated site genuinely orphans the request (and its cascaded Messages transcript)
        // with nothing left to reference. AppGenerationMessage already cascades from Request,
        // so treating the request itself as meaningless without its target site is consistent.
        modelBuilder.Entity<AppGenerationRequest>()
            .HasOne<CmsSite>()
            .WithMany()
            .HasForeignKey(x => x.TargetSiteId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AppGenerationMessage>()
            .HasOne(x => x.Request)
            .WithMany(x => x.Messages)
            .HasForeignKey(x => x.AppGenerationRequestId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AppGenerationMessage>().HasIndex(x => new { x.AppGenerationRequestId, x.CreatedAt });

        modelBuilder.Entity<LiveShowSession>().HasIndex(x => x.Status);
        modelBuilder.Entity<LiveShowSession>().HasIndex(x => x.InviteToken).IsUnique();
        modelBuilder.Entity<LiveShowRecording>()
            .HasOne<LiveShowSession>()
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<LiveShowRecording>().HasIndex(x => x.SessionId);

        modelBuilder.Entity<CongressionalFloorTranscript>().HasIndex(x => new { x.Chamber, x.SessionDate }).IsUnique();

        modelBuilder.Entity<PodcastListenProgress>()
            .HasOne<PodcastEpisode>()
            .WithMany()
            .HasForeignKey(x => x.EpisodeId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PodcastListenProgress>().HasIndex(x => new { x.Username, x.EpisodeId }).IsUnique();

        modelBuilder.Entity<AutomationWorkflow>().HasIndex(x => x.Status);
        modelBuilder.Entity<AutomationWorkflow>().HasIndex(x => x.Name);
        modelBuilder.Entity<AutomationWorkflow>().HasIndex(x => x.WebhookPath).IsUnique();
        modelBuilder.Entity<AutomationWorkflow>().HasIndex(x => new { x.Status, x.NextScheduledAtUnixSeconds });
        modelBuilder.Entity<AutomationWorkflow>().HasIndex(x => new { x.Status, x.TriggerWikiDatabaseId });
        modelBuilder.Entity<AutomationNode>()
            .HasOne(x => x.Workflow)
            .WithMany(x => x.Nodes)
            .HasForeignKey(x => x.WorkflowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationNode>().HasIndex(x => new { x.WorkflowId, x.Name }).IsUnique();
        modelBuilder.Entity<AutomationConnection>()
            .HasOne(x => x.Workflow)
            .WithMany(x => x.Connections)
            .HasForeignKey(x => x.WorkflowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationConnection>()
            .HasIndex(x => new { x.WorkflowId, x.SourceNodeId, x.SourceOutput, x.TargetNodeId, x.TargetInput })
            .IsUnique();
        modelBuilder.Entity<AutomationWorkflowVersion>()
            .HasOne(x => x.Workflow)
            .WithMany(x => x.Versions)
            .HasForeignKey(x => x.WorkflowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationWorkflowVersion>()
            .HasIndex(x => new { x.WorkflowId, x.VersionNumber })
            .IsUnique();
        modelBuilder.Entity<AutomationCredential>().HasIndex(x => x.Name);
        modelBuilder.Entity<AutomationExecution>()
            .HasOne(x => x.Workflow)
            .WithMany()
            .HasForeignKey(x => x.WorkflowId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationExecution>()
            .HasIndex(x => new { x.WorkflowId, x.StartedAtUnixSeconds });
        modelBuilder.Entity<AutomationExecution>().HasIndex(x => x.Status);
        modelBuilder.Entity<AutomationExecution>()
            .HasIndex(x => new { x.Status, x.ResumeAtUnixSeconds });
        modelBuilder.Entity<AutomationExecution>().HasIndex(x => x.ResumeToken).IsUnique();
        modelBuilder.Entity<AutomationNodeExecution>()
            .HasOne(x => x.Execution)
            .WithMany(x => x.NodeExecutions)
            .HasForeignKey(x => x.ExecutionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationNodeExecution>()
            .HasIndex(x => new { x.ExecutionId, x.StartedAtUnixSeconds });
        modelBuilder.Entity<AutomationFailureAcknowledgement>()
            .HasOne(x => x.Execution)
            .WithMany()
            .HasForeignKey(x => x.ExecutionId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<AutomationFailureAcknowledgement>()
            .HasIndex(x => x.ExecutionId)
            .IsUnique();

        modelBuilder.Entity<WikiDatabaseRowStatusChange>().HasIndex(x => new { x.WikiDatabaseId, x.AtUnixSeconds });
        modelBuilder.Entity<WikiDatabaseRowStatusChange>().HasIndex(x => x.RowId);
        modelBuilder.Entity<KanbanBoardSettings>().HasIndex(x => x.WikiDatabaseId).IsUnique();
        modelBuilder.Entity<BoardCardLink>(entity =>
        {
            entity.Property(x => x.Kind).HasMaxLength(20);
            entity.HasIndex(x => new { x.RowId, x.Kind, x.TargetId }).IsUnique();
            entity.HasIndex(x => x.WikiDatabaseId);
            entity.HasIndex(x => new { x.Kind, x.TargetId });
        });
        modelBuilder.Entity<TimeEntry>().HasIndex(x => x.BoardCardId);
        modelBuilder.Entity<BoardCardVote>(entity =>
        {
            entity.Property(x => x.VoterHash).HasMaxLength(64);
            entity.HasIndex(x => new { x.RowId, x.VoterHash }).IsUnique();
            entity.HasIndex(x => x.WikiDatabaseId);
        });
        modelBuilder.Entity<BoardNotification>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(128);
            entity.Property(x => x.Kind).HasMaxLength(32);
            entity.Property(x => x.Key).HasMaxLength(32);
            entity.HasIndex(x => new { x.Username, x.RowId, x.Kind, x.Key }).IsUnique();
            entity.HasIndex(x => new { x.Username, x.ReadAt });
        });
    }

    private void SynchronizeNewsItemTimestamps()
    {
        foreach (var entry in ChangeTracker.Entries<NewsItem>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            entry.Entity.FetchedAtUnixSeconds = entry.Entity.FetchedAt.ToUnixTimeSeconds();
            entry.Entity.PublishedAtUnixSeconds = entry.Entity.PublishedAt?.ToUnixTimeSeconds();
        }

        foreach (var entry in ChangeTracker.Entries<LocalEvent>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            entry.Entity.StartAtUnixSeconds = entry.Entity.StartAt.ToUnixTimeSeconds();
            entry.Entity.EndAtUnixSeconds = (entry.Entity.EndAt ?? entry.Entity.StartAt).ToUnixTimeSeconds();
        }

        foreach (var entry in ChangeTracker.Entries<Article>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            entry.Entity.PublishedAtUnixSeconds = entry.Entity.PublishedAt?.ToUnixTimeSeconds();
        }
    }

    // Project Rewire (14-12-26): every table is per person, so each leads its indexes with Username.
    private static void ConfigureRewire(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RewireSettings>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.TimeZoneId).HasMaxLength(64);
            entity.HasIndex(x => x.Username).IsUnique();
        });
        modelBuilder.Entity<RewireLoop>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.SeedKey).HasMaxLength(64);
            entity.Property(x => x.Name).HasMaxLength(120);
            entity.Property(x => x.Status).HasMaxLength(16);
            entity.HasIndex(x => new { x.Username, x.SortOrder });
        });
        modelBuilder.Entity<RewireCheckIn>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Kind).HasMaxLength(16);
            entity.HasIndex(x => new { x.Username, x.LocalDate, x.Kind }).IsUnique();
        });
        modelBuilder.Entity<RewireEvent>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Trigger).HasMaxLength(500);
            entity.HasIndex(x => new { x.Username, x.OccurredAtUnixSeconds });
            entity.HasIndex(x => x.LoopId);
        });
        modelBuilder.Entity<RewireExercise>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.SeedKey).HasMaxLength(64);
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.Property(x => x.Category).HasMaxLength(64);
            entity.HasIndex(x => new { x.Username, x.Category });
        });
        modelBuilder.Entity<RewireEnrollment>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.ProgramKey).HasMaxLength(64);
            entity.Property(x => x.ProgramName).HasMaxLength(200);
            entity.Property(x => x.Status).HasMaxLength(16);
            entity.HasIndex(x => new { x.Username, x.Status });
        });
        modelBuilder.Entity<RewireAssignment>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.Property(x => x.PhaseName).HasMaxLength(120);
            entity.Property(x => x.Category).HasMaxLength(64);
            entity.Property(x => x.Status).HasMaxLength(16);
            entity.HasIndex(x => new { x.Username, x.ScheduledDate });
            entity.HasIndex(x => new { x.EnrollmentId, x.DayNumber });
        });
        modelBuilder.Entity<RewireGoal>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Kind).HasMaxLength(16);
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.Property(x => x.Status).HasMaxLength(16);
            entity.HasIndex(x => new { x.Username, x.Status });
        });
        modelBuilder.Entity<RewireGoalEntry>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.HasIndex(x => new { x.GoalId, x.LocalDate }).IsUnique();
            entity.HasIndex(x => new { x.Username, x.LocalDate });
        });
        modelBuilder.Entity<RewireCoachSession>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Mode).HasMaxLength(16);
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.HasIndex(x => new { x.Username, x.LastActivityUnixSeconds });
        });
        modelBuilder.Entity<RewireCoachMessage>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.Role).HasMaxLength(8);
            entity.Property(x => x.Source).HasMaxLength(8);
            entity.HasIndex(x => new { x.SessionId, x.Sequence });
        });
        modelBuilder.Entity<RewireWeeklyReview>(entity =>
        {
            entity.Property(x => x.Username).HasMaxLength(256);
            entity.Property(x => x.InterpretationSource).HasMaxLength(8);
            entity.HasIndex(x => new { x.Username, x.WeekStart }).IsUnique();
        });
    }

    // Migrates the module's original hardcoded in-memory reference data (2 sources, 5
    // entries) into the database as the initial seed, so wiring it up to real
    // persistence doesn't lose the existing content. CreatedAt/CreatedBy must be
    // literal (not DateTimeOffset.UtcNow) since HasData snapshots values at migration-
    // generation time.
    private static void SeedCmsKnowledge(ModelBuilder modelBuilder)
    {
        var seededAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const string seededBy = "seed";

        var wpSourceId = new Guid("11111111-1111-1111-1111-111111111101");
        var elementorSourceId = new Guid("11111111-1111-1111-1111-111111111102");

        modelBuilder.Entity<CmsKnowledgeSource>().HasData(
            new CmsKnowledgeSource
            {
                Id = wpSourceId,
                Key = "wp-clean-room",
                Name = "WordPress Workflow Reference (Clean Room)",
                LicenseNotes = "Do not copy source code or proprietary assets. Reimplement behavior only.",
                UsageGuidance = "Use as product behavior inspiration for workflows, content modeling, and admin UX.",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeSource
            {
                Id = elementorSourceId,
                Key = "elementor-clean-room",
                Name = "Elementor Workflow Reference (Clean Room)",
                LicenseNotes = "Do not clone protected UI/brand assets. Build original controls and layouts.",
                UsageGuidance = "Use as inspiration for visual editing flow, section nesting, and style controls.",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            });

        modelBuilder.Entity<CmsKnowledgeEntry>().HasData(
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222201"),
                SourceId = wpSourceId,
                Capability = "Template hierarchy and routing",
                WorkflowSummary = "Resolve route to the best matching template with fallback layers.",
                ImplementationHint = "Model template precedence in application logic and store template metadata separately from page content.",
                SuggestedBlocksCsv = "template-slot,dynamic-region,route-layout",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222202"),
                SourceId = wpSourceId,
                Capability = "Content revision workflow",
                WorkflowSummary = "Draft, review, approve, and publish content versions with audit history.",
                ImplementationHint = "Store immutable revisions and transition events so publish rollback remains safe.",
                SuggestedBlocksCsv = "revision-timeline,approval-gate,publish-status",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222203"),
                SourceId = elementorSourceId,
                Capability = "Visual section/column composition",
                WorkflowSummary = "Construct pages from nested sections, columns, and widget blocks.",
                ImplementationHint = "Use JSON schema versioning for block trees and validate depth/width constraints.",
                SuggestedBlocksCsv = "section,column,widget-container",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222204"),
                SourceId = elementorSourceId,
                Capability = "Responsive style controls",
                WorkflowSummary = "Define per-breakpoint spacing, typography, and visibility controls.",
                ImplementationHint = "Store style settings as breakpoint maps with a deterministic fallback chain.",
                SuggestedBlocksCsv = "responsive-style,breakpoint-rule,visibility-toggle",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222205"),
                SourceId = wpSourceId,
                Capability = "Plugin-like extension points",
                WorkflowSummary = "Allow modular feature packs to register capabilities without core rewrites.",
                ImplementationHint = "Add capability registration contracts and sandbox execution boundaries.",
                SuggestedBlocksCsv = "extension-hook,capability-registration,feature-toggle",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            });

        SeedMoreCmsKnowledge(modelBuilder, wpSourceId, elementorSourceId, seededAt, seededBy);
    }

    // Second seeding pass (Phase 5 "Big Vision" scoping round) - more clean-room behavioral
    // notes on commonly-requested WordPress/Elementor capabilities this app doesn't have yet,
    // covering gaps identified when picking "dynamic content widgets" as the first one to
    // actually build (see the posts-grid widget in CmsBlockHtmlRenderer.cs). Same rules as
    // the original 5: describe behavior/workflow only, never copy source or proprietary
    // assets - see each source's LicenseNotes.
    private static void SeedMoreCmsKnowledge(
        ModelBuilder modelBuilder, Guid wpSourceId, Guid elementorSourceId, DateTimeOffset seededAt, string seededBy)
    {
        modelBuilder.Entity<CmsKnowledgeEntry>().HasData(
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222206"),
                SourceId = wpSourceId,
                Capability = "Dynamic content loops",
                WorkflowSummary = "Pull a filtered, ordered, live list of content items into a page instead of hand-placing each one.",
                ImplementationHint = "Parameterize source/filter/sort/limit on the widget and re-query at render time so the block always reflects current data - never bake the list into stored page content.",
                SuggestedBlocksCsv = "posts-grid,query-loop,content-source-picker",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222207"),
                SourceId = elementorSourceId,
                Capability = "Popup builder with trigger rules",
                WorkflowSummary = "A modal with its own mini layout tree, shown based on a trigger condition (page load delay, exit intent, click, scroll depth) rather than being embedded inline in the page.",
                ImplementationHint = "Model a popup as its own small layout document plus a separate trigger-rule record, and render it through the same block renderer used for regular pages so widget support stays in sync automatically.",
                SuggestedBlocksCsv = "popup,trigger-rule,modal-overlay",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222208"),
                SourceId = wpSourceId,
                Capability = "Custom fields / structured metadata",
                WorkflowSummary = "Attach arbitrary typed key-value fields to a content item beyond its fixed schema, without a database migration per field.",
                ImplementationHint = "Store as a JSON dictionary column with a lightweight per-content-type field-definition list, so new fields stay both renderable and editable without ad hoc columns.",
                SuggestedBlocksCsv = "custom-field,field-schema,meta-panel",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-222222222209"),
                SourceId = elementorSourceId,
                Capability = "Theme builder: reusable header/footer templates",
                WorkflowSummary = "Define a header and footer once per site, edited like any other block layout, and have every page pull from it instead of each page carrying its own nav rendering.",
                ImplementationHint = "Model header/footer as their own special-purpose layout documents stored per-site and merged into the page at render time, ahead of/after the page's own sections.",
                SuggestedBlocksCsv = "site-header,site-footer,template-part",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-22222222020a"),
                SourceId = wpSourceId,
                Capability = "Widget areas / sidebars",
                WorkflowSummary = "Named, swappable content regions that live outside the main page flow (e.g. a blog sidebar) and can hold any widget independent of the page's own content.",
                ImplementationHint = "Define named regions per template/site, and let the same widget vocabulary used for page content be dropped into a region - don't invent a parallel widget system just for regions.",
                SuggestedBlocksCsv = "widget-area,sidebar-region,region-slot",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            },
            new CmsKnowledgeEntry
            {
                Id = new Guid("22222222-2222-2222-2222-22222222020b"),
                SourceId = elementorSourceId,
                Capability = "Conditional display rules",
                WorkflowSummary = "Show or hide a section/widget based on device size, logged-in role, or a date range, rather than it always rendering.",
                ImplementationHint = "Attach a small rule set to a layout node evaluated at render time, defaulting to \"always visible\" so existing content renders unchanged when no rule is set.",
                SuggestedBlocksCsv = "display-condition,role-visibility,scheduled-visibility",
                CreatedAt = seededAt,
                CreatedBy = seededBy
            });
    }
}
