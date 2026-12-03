using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace GwsBusinessSuite.Application.Abstractions;

public interface IAppDbContext : IAsyncDisposable
{
    DbSet<Contact> Contacts { get; }
    DbSet<ContactActivity> ContactActivities { get; }
    DbSet<ClientPortalLoginToken> ClientPortalLoginTokens { get; }
    DbSet<Deal> Deals { get; }
    DbSet<Invoice> Invoices { get; }
    DbSet<TimeEntry> TimeEntries { get; }
    DbSet<InvoiceLineItem> InvoiceLineItems { get; }
    DbSet<BillingSettings> BillingSettings { get; }
    DbSet<WikiDatabaseRowStatusChange> WikiDatabaseRowStatusChanges { get; }
    DbSet<KanbanBoardSettings> KanbanBoardSettings { get; }
    DbSet<BoardCardLink> BoardCardLinks { get; }
    DbSet<BoardCardVote> BoardCardVotes { get; }
    DbSet<BoardNotification> BoardNotifications { get; }
    DbSet<SupportTicket> SupportTickets { get; }
    DbSet<SupportTicketMessage> SupportTicketMessages { get; }
    DbSet<SupportTicketAttachment> SupportTicketAttachments { get; }
    DbSet<SupportTicketCannedResponse> SupportTicketCannedResponses { get; }
    DbSet<BookingType> BookingTypes { get; }
    DbSet<Booking> Bookings { get; }
    DbSet<BookingCalendarFeed> BookingCalendarFeeds { get; }
    DbSet<BookingCalendarSettings> BookingCalendarSettings { get; }
    DbSet<EmailCampaign> EmailCampaigns { get; }
    DbSet<EmailCampaignStep> EmailCampaignSteps { get; }
    DbSet<EmailCampaignEnrollment> EmailCampaignEnrollments { get; }
    DbSet<EmailCampaignSendLog> EmailCampaignSendLogs { get; }
    DbSet<EmailCampaignSubscription> EmailCampaignSubscriptions { get; }
    DbSet<ArticleAnnouncement> ArticleAnnouncements { get; }
    DbSet<ArticleAnnouncementDelivery> ArticleAnnouncementDeliveries { get; }
    DbSet<SeoAuditRun> SeoAuditRuns { get; }
    DbSet<ContentLocalization> ContentLocalizations { get; }
    DbSet<WikiPage> WikiPages { get; }
    DbSet<WikiPageRevision> WikiPageRevisions { get; }
    DbSet<SentinelPageTemplate> SentinelPageTemplates { get; }
    DbSet<SentinelBlockTemplate> SentinelBlockTemplates { get; }
    DbSet<SentinelDatabaseTemplate> SentinelDatabaseTemplates { get; }
    DbSet<SentinelNavigationEntry> SentinelNavigationEntries { get; }
    DbSet<SentinelSavedSearch> SentinelSavedSearches { get; }
    DbSet<CameraFavorite> CameraFavorites { get; }
    DbSet<CameraSourceReview> CameraSourceReviews { get; }
    DbSet<NewsWatchSettings> NewsWatchSettings { get; }
    DbSet<NewsReadMark> NewsReadMarks { get; }
    DbSet<SavedNewsArticle> SavedNewsArticles { get; }
    DbSet<NewsCollectionItem> NewsCollectionItems { get; }
    DbSet<FollowedNewsAuthor> FollowedNewsAuthors { get; }
    DbSet<NewsTrendDay> NewsTrendDays { get; }
    DbSet<CivicWatchSettings> CivicWatchSettings { get; }
    DbSet<WatchedBill> WatchedBills { get; }
    DbSet<CivicItemSighting> CivicItemSightings { get; }
    DbSet<CivicMeetingDocument> CivicMeetingDocuments { get; }
    DbSet<CivicWatchUserState> CivicWatchUserStates { get; }
    DbSet<CivicMemberVote> CivicMemberVotes { get; }
    DbSet<OverwatchWatchArea> OverwatchWatchAreas { get; }
    DbSet<OverwatchAreaAlert> OverwatchAreaAlerts { get; }
    DbSet<OverwatchTrip> OverwatchTrips { get; }
    DbSet<ThreatWatchAsset> ThreatWatchAssets { get; }
    DbSet<ThreatStackItem> ThreatStackItems { get; }
    DbSet<ThreatFinding> ThreatFindings { get; }
    DbSet<ThreatInvestigation> ThreatInvestigations { get; }
    DbSet<ThreatMonitorSettings> ThreatMonitorSettings { get; }
    DbSet<ThreatIntelUserState> ThreatIntelUserStates { get; }
    DbSet<SentinelDiscussion> SentinelDiscussions { get; }
    DbSet<SentinelDiscussionComment> SentinelDiscussionComments { get; }
    DbSet<SentinelDiscussionReaction> SentinelDiscussionReactions { get; }
    DbSet<SentinelNotification> SentinelNotifications { get; }
    DbSet<SentinelPageSuggestion> PageSuggestions { get; }
    DbSet<SentinelClipToken> SentinelClipTokens { get; }
    DbSet<SentinelMailboxSettings> SentinelMailboxSettings { get; }
    DbSet<MailServerSettings> MailServerSettings { get; }
    DbSet<MailAccount> MailAccounts { get; }
    DbSet<MailMessageTab> MailMessageTabs { get; }
    DbSet<MailSenderTab> MailSenderTabs { get; }
    DbSet<MailRule> MailRules { get; }
    DbSet<MailRuleSeen> MailRuleSeen { get; }
    DbSet<MailScheduledSend> MailScheduledSends { get; }
    DbSet<MailSnooze> MailSnoozes { get; }
    DbSet<SentinelInboundEmail> SentinelInboundEmails { get; }
    DbSet<SupportMailboxSettings> SupportMailboxSettings { get; }
    DbSet<SupportInboundEmail> SupportInboundEmails { get; }
    DbSet<SentinelPageType> SentinelPageTypes { get; }
    DbSet<SentinelPageTypeAssignment> SentinelPageTypeAssignments { get; }
    DbSet<SentinelOfflinePage> SentinelOfflinePages { get; }
    DbSet<SentinelUnlockGrant> SentinelUnlockGrants { get; }
    DbSet<SentinelLockPin> SentinelLockPins { get; }
    DbSet<SentinelPasskey> SentinelPasskeys { get; }
    DbSet<SentinelDeviceKey> SentinelDeviceKeys { get; }
    DbSet<PageReminder> PageReminders { get; }
    DbSet<OverwatchCameraWatchState> OverwatchCameraWatchStates { get; }
    DbSet<OverwatchIncidentSighting> OverwatchIncidentSightings { get; }
    DbSet<OverwatchBriefingSubscription> OverwatchBriefingSubscriptions { get; }
    DbSet<OverwatchMapNote> OverwatchMapNotes { get; }
    DbSet<UserShortcut> UserShortcuts { get; }
    DbSet<AdminListView> AdminListViews { get; }
    DbSet<UserPreference> UserPreferences { get; }
    DbSet<UserNotificationState> UserNotificationStates { get; }
    DbSet<SentinelQuestion> SentinelQuestions { get; }
    DbSet<PageTag> PageTags { get; }
    DbSet<PageView> PageViews { get; }
    DbSet<SentinelWorkspaceMember> SentinelWorkspaceMembers { get; }
    DbSet<SentinelWorkspace> SentinelWorkspaces { get; }
    DbSet<SentinelWorkspaceMembership> SentinelWorkspaceMemberships { get; }
    DbSet<SentinelResourcePermission> SentinelResourcePermissions { get; }
    DbSet<SentinelPublicShare> SentinelPublicShares { get; }
    DbSet<SentinelPresenceLease> SentinelPresenceLeases { get; }
    DbSet<SentinelAiRun> SentinelAiRuns { get; }
    DbSet<SentinelAgentAction> SentinelAgentActions { get; }
    DbSet<SentinelAgentMemory> SentinelAgentMemories { get; }
    DbSet<SentinelImportedFile> SentinelImportedFiles { get; }
    DbSet<WikiDatabase> WikiDatabases { get; }
    DbSet<WikiDatabaseProperty> WikiDatabaseProperties { get; }
    DbSet<WikiDatabaseRow> WikiDatabaseRows { get; }
    DbSet<WikiDatabaseRowTemplate> WikiDatabaseRowTemplates { get; }
    DbSet<WikiDatabaseRowRecurrence> WikiDatabaseRowRecurrences { get; }
    DbSet<WikiDatabaseRowRevision> WikiDatabaseRowRevisions { get; }
    DbSet<WikiDatabaseView> WikiDatabaseViews { get; }
    DbSet<WikiDatabaseViewPersonalization> WikiDatabaseViewPersonalizations { get; }
    DbSet<CmsSite> CmsSites { get; }
    DbSet<CmsPage> CmsPages { get; }
    DbSet<CmsPageCategory> CmsPageCategories { get; }
    DbSet<CmsPageProperty> CmsPageProperties { get; }
    DbSet<GlobalBlock> GlobalBlocks { get; }
    DbSet<MediaAsset> MediaAssets { get; }
    DbSet<FormSubmission> FormSubmissions { get; }
    DbSet<Comment> Comments { get; }
    DbSet<DockerHealthAlert> DockerHealthAlerts { get; }
    DbSet<DockerActionLog> DockerActionLogs { get; }
    DbSet<DigitalOceanSettings> DigitalOceanSettings { get; }
    DbSet<CmsPageRevision> CmsPageRevisions { get; }
    DbSet<AffiliateOffer> AffiliateOffers { get; }
    DbSet<SeoArticleDraft> SeoArticleDrafts { get; }
    DbSet<SeoArticleAffiliatePlacement> SeoArticleAffiliatePlacements { get; }
    DbSet<SeoArticleAffiliateInteraction> SeoArticleAffiliateInteractions { get; }
    DbSet<SeoArticleWorkflowEvent> SeoArticleWorkflowEvents { get; }
    DbSet<SeoArticleDraftRevision> SeoArticleDraftRevisions { get; }
    DbSet<CjConnectorSettings> CjConnectorSettings { get; }
    DbSet<SiteSettings> SiteSettings { get; }
    DbSet<Article> Articles { get; }
    DbSet<ArticleAffiliatePlacement> ArticleAffiliatePlacements { get; }
    DbSet<ArticleAffiliateRotation> ArticleAffiliateRotations { get; }
    DbSet<ArticleAffiliateSuggestion> ArticleAffiliateSuggestions { get; }
    DbSet<ArticleAffiliateClick> ArticleAffiliateClicks { get; }
    DbSet<CjCommissionRecord> CjCommissionRecords { get; }
    DbSet<WebAnalyticsEvent> WebAnalyticsEvents { get; }
    DbSet<BusinessIntelligenceWidget> BusinessIntelligenceWidgets { get; }
    DbSet<BiReportSubscription> BiReportSubscriptions { get; }
    DbSet<MindMap> MindMaps { get; }
    DbSet<AnalyticsGoal> AnalyticsGoals { get; }
    DbSet<AnalyticsFunnel> AnalyticsFunnels { get; }
    DbSet<AnalyticsFunnelStep> AnalyticsFunnelSteps { get; }
    DbSet<AnalyticsSegment> AnalyticsSegments { get; }
    DbSet<AnalyticsSegmentRule> AnalyticsSegmentRules { get; }
    DbSet<AnalyticsAnnotation> AnalyticsAnnotations { get; }
    DbSet<AnalyticsReportSchedule> AnalyticsReportSchedules { get; }
    DbSet<SocialAccount> SocialAccounts { get; }
    DbSet<SocialPost> SocialPosts { get; }
    DbSet<SocialPostTarget> SocialPostTargets { get; }
    DbSet<SocialPostAlert> SocialPostAlerts { get; }
    DbSet<AppUser> AppUsers { get; }
    DbSet<DeveloperApiKey> DeveloperApiKeys { get; }
    DbSet<SemanticSearchDocument> SemanticSearchDocuments { get; }
    DbSet<WatchedTopic> WatchedTopics { get; }
    DbSet<NewsItem> NewsItems { get; }
    DbSet<LocalEvent> LocalEvents { get; }
    DbSet<SentinelCommandDefinition> SentinelCommandDefinitions { get; }
    DbSet<SentinelAgentPreference> SentinelAgentPreferences { get; }
    DbSet<SentinelRoutine> SentinelRoutines { get; }
    DbSet<SentinelRoutingScore> SentinelRoutingScores { get; }
    DbSet<SentinelMiss> SentinelMisses { get; }
    DbSet<SentinelStandingQuestion> SentinelStandingQuestions { get; }
    DbSet<PodcastShow> PodcastShows { get; }
    DbSet<PodcastEpisode> PodcastEpisodes { get; }
    DbSet<CmsKnowledgeSource> CmsKnowledgeSources { get; }
    DbSet<CmsKnowledgeEntry> CmsKnowledgeEntries { get; }
    DbSet<AppGenerationRequest> AppGenerationRequests { get; }
    DbSet<AppGenerationMessage> AppGenerationMessages { get; }
    DbSet<LiveShowSession> LiveShowSessions { get; }
    DbSet<LiveShowRecording> LiveShowRecordings { get; }
    DbSet<PodcastListenProgress> PodcastListenProgresses { get; }
    DbSet<AutomationWorkflow> AutomationWorkflows { get; }
    DbSet<AutomationNode> AutomationNodes { get; }
    DbSet<AutomationConnection> AutomationConnections { get; }
    DbSet<AutomationWorkflowVersion> AutomationWorkflowVersions { get; }
    DbSet<AutomationCredential> AutomationCredentials { get; }
    DbSet<AutomationExecution> AutomationExecutions { get; }
    DbSet<AutomationNodeExecution> AutomationNodeExecutions { get; }
    DbSet<AutomationFailureAcknowledgement> AutomationFailureAcknowledgements { get; }
    DbSet<AutomationWorkflowTemplate> AutomationWorkflowTemplates { get; }
    DbSet<SecurityAuditEvent> SecurityAuditEvents { get; }
    DbSet<PrivacyRetentionPolicy> PrivacyRetentionPolicies { get; }
    DbSet<PrivacyRequest> PrivacyRequests { get; }
    DbSet<SecurityIncident> SecurityIncidents { get; }
    DbSet<SecurityIncidentUpdate> SecurityIncidentUpdates { get; }
    DbSet<CongressionalFloorTranscript> CongressionalFloorTranscripts { get; }
    DbSet<WikiSyncedBlockSource> WikiSyncedBlockSources { get; }
    DbSet<MobileDeviceRegistration> MobileDeviceRegistrations { get; }
    DbSet<MemberProfile> MemberProfiles { get; }
    DbSet<Department> Departments { get; }
    DbSet<DepartmentMembership> DepartmentMemberships { get; }
    DbSet<ChatMessageAttachment> ChatMessageAttachments { get; }
    DbSet<ActivityEvent> ActivityEvents { get; }
    DbSet<ChatThread> ChatThreads { get; }
    DbSet<ChatThreadParticipant> ChatThreadParticipants { get; }
    DbSet<ChatMessage> ChatMessages { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    // For multi-step writes that must be all-or-nothing (e.g. AppGenerationService.ApproveAsync
    // creating several CmsPages) - most callers never need this, since a single SaveChangesAsync
    // is already atomic on its own.
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates standalone <see cref="IAppDbContext"/> instances that are not tied to the
/// caller's DI scope. Use this for work that spans a long-running external call (e.g. an
/// Ollama generation request) so a Blazor Server circuit disconnecting mid-call can't
/// dispose the context out from under a pending save.
/// </summary>
public interface IAppDbContextFactory
{
    Task<IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default);
}
