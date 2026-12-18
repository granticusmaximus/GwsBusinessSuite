using GwsBusinessSuite.Domain.Common;

namespace GwsBusinessSuite.Domain.Entities;

public static class AppRoles
{
    public const string Admin        = "Admin";
    public const string Author       = "Author";
    public const string Contributor  = "Contributor";
    public const string Intelligence = "Intelligence";

    // Roles that have access to the general staff portal (/admin dashboard, Community, etc.).
    public static readonly string[] Portal = [Admin, Author, Contributor];

    public static readonly string[] All = [Admin, Author, Contributor, Intelligence];
}

public sealed class AppUser : AuditableEntity
{
    public required string Username     { get; set; }
    public string PasswordHash          { get; set; } = string.Empty;
    public string Role                  { get; set; } = AppRoles.Author;
    public bool   IsActive              { get; set; } = true;

    // Reset to 0 on a successful login; incremented on each failed attempt while not
    // already locked out. Reaching Application.Users.LoginLockoutPolicy.MaxFailedAttempts
    // sets LockoutEndAt and resets this back to 0, so counting starts fresh after the
    // lockout expires (or is cleared early by an admin via UnlockUserAsync).
    public int FailedLoginAttempts      { get; set; }
    public DateTimeOffset? LockoutEndAt { get; set; }

    // Mandatory portal MFA. The TOTP seed is protected with ASP.NET Core Data
    // Protection; recovery codes are stored only as SHA-256 hashes. A nullable last
    // step prevents accepting the same authenticator code twice in one time window.
    public bool MfaEnabled { get; set; }
    public string MfaSecretProtected { get; set; } = string.Empty;
    public string MfaRecoveryCodeHashesJson { get; set; } = "[]";
    public long? MfaLastAcceptedStep { get; set; }
    public DateTimeOffset? MfaEnrolledAt { get; set; }

    // Accounts set up by the app's owner (12-12-26, Grant): the address account emails go to (the
    // set-your-password link, security notices, notifications), set when the owner creates it.
    public string Email { get; set; } = string.Empty;
    // Changes whenever a password is set or the owner turns the account off or on: every session
    // signed in with the old value ends (PortalSessionCookie, the circuit's revalidation).
    public string SecurityStamp { get; set; } = string.Empty;
    // A one-time set-your-password link: only its SHA-256 is kept; it lasts 48 hours, works once.
    public string? PasswordSetupTokenHash { get; set; }
    public DateTimeOffset? PasswordSetupExpiresAt { get; set; }
    public DateTimeOffset? PasswordSetAt { get; set; }
}

// A browser or app someone has signed in from (12-12-26): a sign-in from one not seen before
// emails them. Only a hash of the device cookie is stored.
public sealed class AppUserDevice : AuditableEntity
{
    public Guid AppUserId { get; set; }
    public required string DeviceHash { get; set; }
    public string Label { get; set; } = string.Empty;
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

// Machine credential for the outbound developer API. Only a SHA-256 hash of the complete
// issued key is persisted; KeyPrefix is a non-secret selector/display hint used to find the
// candidate row without scanning every key. The plaintext key is returned exactly once.
public sealed class DeveloperApiKey : AuditableEntity
{
    public required string Name { get; set; }
    public required string KeyPrefix { get; set; }
    public required string KeyHash { get; set; }
    public required string ScopesCsv { get; set; }
    public int RateLimitPerMinute { get; set; } = 60;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public long RequestCount { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
}

// One normalized, searchable representation of an application record. Embeddings remain in
// the primary SQLite database as compact float32 BLOBs so backups/restores are atomic with the
// source data. SourceType + SourceId is the durable identity; ParentId points a database-row
// document at its access-controlled parent database.
public sealed class SemanticSearchDocument : AuditableEntity
{
    public required string SourceType { get; set; }
    public Guid SourceId { get; set; }
    public Guid? ParentId { get; set; }
    public required string Title { get; set; }
    public required string Content { get; set; }
    public required string ContentHash { get; set; }
    public required string EmbeddingModel { get; set; }
    public int Dimensions { get; set; }
    public byte[] Embedding { get; set; } = [];
    public DateTimeOffset IndexedAt { get; set; }
}

public static class SeoArticleDraftStatuses
{
    public const string Draft = "Draft";
    public const string PendingReview = "PendingReview";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class SeoArticleWorkflowEventTypes
{
    public const string Generated = "Generated";
    public const string Revised = "Revised";
    public const string ManuallyEdited = "ManuallyEdited";
    public const string Approved = "Approved";
    public const string PublishedToSite = "PublishedToSite";
    public const string Rejected = "Rejected";
    public const string HeroImageRegenerated = "HeroImageRegenerated";
    public const string RevisionRestored = "RevisionRestored";
}

public static class ArticleStatuses
{
    public const string Draft = "Draft";
    public const string PendingReview = "PendingReview";
    public const string Published = "Published";
}

public static class ArticleSource
{
    public const string OllamaGenerated = "OllamaGenerated";
    public const string Manual = "Manual";
}

public static class AffiliateInteractionEventTypes
{
    public const string Impression = "Impression";
    public const string Click = "Click";
}

public static class ContactStatuses
{
    public const string Lead = "Lead";
    public const string Prospect = "Prospect";
    public const string Customer = "Customer";
    public const string Inactive = "Inactive";

    public static readonly string[] All = [Lead, Prospect, Customer, Inactive];
}

public sealed class Contact : AuditableEntity
{
    public required string FullName { get; set; }
    public string? Email { get; set; }
    public string? Company { get; set; }
    // Where the client is (19-11-26, client impact alerts): what was typed, and where it geocoded to.
    public string? Location { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string Status { get; set; } = ContactStatuses.Lead;
    public DateTimeOffset? FollowUpDate { get; set; }
    public DateTimeOffset? TrashedAt { get; set; }
    // Set the first time an invoice is sent to this contact (BillingService creates the
    // Stripe Customer lazily on first send, then reuses it for every later invoice) - null
    // for every contact until then, including contacts who never get billed.
    public string? StripeCustomerId { get; set; }
    // Null = subscribed. Set = suppressed from every campaign send, checked before each one -
    // a global opt-out, not per-campaign, matching how most small-team marketing tools treat
    // "unsubscribe" by default. The unsubscribe link itself needs no token storage at all -
    // EmailCampaignService encrypts this contact's Id directly via IDataProtectionProvider
    // (same mechanism as the OAuth connect-flow state elsewhere in this app) into a durable,
    // non-expiring link that decrypts back to the Id on click, so every email ever sent keeps
    // working rather than needing a stored, reusable token.
    public DateTimeOffset? UnsubscribedFromCampaignsAt { get; set; }
}

// Append-only note/activity log for a contact - CreatedAt/CreatedBy from AuditableEntity
// double as "when" and "who logged it"; entries are never edited or reordered.
public sealed class ContactActivity : AuditableEntity
{
    public Guid ContactId { get; set; }
    public required string Note { get; set; }
}

// Passwordless client-portal sign-in. A contact enters their email; if it matches a real
// Contact.Email, one of these is minted and emailed as a single-use link - no password is ever
// created, stored, or reset for client-portal accounts. ContactId is a loose reference (no
// FK/cascade), same convention as SentinelResourcePermission/SentinelPublicShare's own
// TargetId, since a trashed Contact shouldn't be blocked by a stray token row.
// Named "ClientPortal" (not "Portal") throughout this feature to stay unambiguous against the
// unrelated, pre-existing "PortalAccess" policy and AdminPortal namespace, which refer to the
// internal staff admin app shell (Home.razor's "/admin" dashboard) - a completely different
// concept from this external, contact-facing surface.
public sealed class ClientPortalLoginToken : AuditableEntity
{
    public Guid ContactId { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public string? RequestedFromIp { get; set; }
}

public static class DealStages
{
    public const string Lead = "Lead";
    public const string Qualified = "Qualified";
    public const string ProposalSent = "ProposalSent";
    public const string Negotiation = "Negotiation";
    public const string Won = "Won";
    public const string Lost = "Lost";

    public static readonly string[] All = [Lead, Qualified, ProposalSent, Negotiation, Won, Lost];

    // Won/Lost are terminal - the pipeline board groups everything else as "open".
    public static readonly string[] Open = [Lead, Qualified, ProposalSent, Negotiation];
}

// A sales opportunity tied to a Contact - separate from ContactActivity (a free-text note
// log) because a deal needs its own lifecycle (stage, value, close date) that a contact can
// have several of over time (e.g. a repeat customer with one Won deal and one open Lead).
public sealed class Deal : AuditableEntity
{
    public Guid ContactId { get; set; }
    public required string Title { get; set; }
    public string Stage { get; set; } = DealStages.Lead;
    public decimal ValueUsd { get; set; }
    public DateTimeOffset? ExpectedCloseDate { get; set; }
    // Set when Stage first becomes Won or Lost - lets the pipeline distinguish "closed
    // yesterday" from "closed six months ago" without re-deriving it from UpdatedAt (which
    // also changes for unrelated edits, e.g. fixing a typo in Notes long after closing).
    public DateTimeOffset? ClosedAt { get; set; }
    public string Notes { get; set; } = string.Empty;
    // SQLite/EF Core can't translate a range comparison or ORDER BY against CreatedAt (a
    // DateTimeOffset column) - mirrors WebAnalyticsEvent.OccurredAtUnixSeconds/
    // CjCommissionRecord.CreatedAtUnixSeconds so BI dashboard queries can filter/sort/cap deals
    // in SQL by date range instead of loading the whole table.
    public long CreatedAtUnixSeconds { get; set; }
}

public static class InvoiceStatuses
{
    // A Draft only ever exists locally - nothing is created in Stripe until SendAsync.
    public const string Draft = "Draft";
    public const string Sent = "Sent";
    public const string Paid = "Paid";
    public const string Void = "Void";

    public static readonly string[] All = [Draft, Sent, Paid, Void];
}

// Billing header for a contact - line items are composed and edited locally while Draft, then
// SendInvoiceAsync creates the matching Stripe Customer/InvoiceItems/Invoice on first send and
// hands the customer a Stripe-hosted payment page (StripeHostedInvoiceUrl), so card data never
// touches this app. StripeInvoiceId stays null for a Draft that's never been sent.
public sealed class Invoice : AuditableEntity
{
    public Guid ContactId { get; set; }
    // Optional - an invoice doesn't have to trace back to a specific pipeline deal.
    public Guid? DealId { get; set; }
    public required string Title { get; set; }
    public string Status { get; set; } = InvoiceStatuses.Draft;
    public string Currency { get; set; } = "usd";
    public DateTimeOffset? DueDate { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public string Notes { get; set; } = string.Empty;
    public string? StripeCustomerId { get; set; }
    public string? StripeInvoiceId { get; set; }
    public string? StripeHostedInvoiceUrl { get; set; }
    // Payment reminders: AutoRemind lets the background sweep re-send an overdue invoice
    // (see BillingService.SendDueRemindersAsync); manual reminders count here too.
    public bool AutoRemind { get; set; }
    public int RemindersSent { get; set; }
    public DateTimeOffset? LastReminderAt { get; set; }
    public ICollection<InvoiceLineItem> LineItems { get; set; } = new List<InvoiceLineItem>();
}

public sealed class InvoiceLineItem : AuditableEntity
{
    public Guid InvoiceId { get; set; }
    public required string Description { get; set; }
    // Line order on the invoice (0-based), as entered.
    public int Position { get; set; }
    public int Quantity { get; set; } = 1;
    // In the invoice's Currency (the name predates multi-currency; the column is kept).
    public decimal UnitPriceUsd { get; set; }
    public Invoice? Invoice { get; set; }
}

// Who an invoice is from, as its PDF shows it (one row). Address and PaymentNotes keep their line
// breaks; PaymentNotes is for bank details or terms printed under the total.
public sealed class BillingSettings : AuditableEntity
{
    public string BusinessName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? TaxId { get; set; }
    public string? PaymentNotes { get; set; }
}

// Time spent for a contact - from a start/stop timer (EndedAt null while it runs) or entered by
// hand. Optionally tied to one of the contact's deals or support tickets. Billable entries with no
// InvoiceId are "unbilled"; billing them adds one line to a Draft invoice and sets InvoiceId, which
// is cleared again if that draft is deleted or the invoice voided. Username is the staff member who
// did the work (display label, not an FK - same as SupportTicket.AssignedToUsername).
public sealed class TimeEntry : AuditableEntity
{
    public required string Username { get; set; }
    public Guid ContactId { get; set; }
    public Guid? DealId { get; set; }
    public Guid? TicketId { get; set; }
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    // Mirrors StartedAt for date-range filtering and sorting in SQL (SQLite can't compare or
    // ORDER BY a DateTimeOffset) - same convention as Deal.CreatedAtUnixSeconds.
    public long StartedAtUnixSeconds { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int Minutes { get; set; }
    public bool Billable { get; set; } = true;
    public decimal HourlyRateUsd { get; set; }
    public Guid? InvoiceId { get; set; }
    // The board card the time was spent on (Boards K8c), when started from one.
    public Guid? BoardCardId { get; set; }
}

// A board card's link to a CRM contact, support ticket or invoice (Boards K8c). Kind is one of
// KanbanLinkKinds; TargetId that record's id. No foreign key: a deleted record leaves the link,
// which then shows as gone rather than vanishing from under the card.
// A vote on a public roadmap's card (Boards K8e). VoterHash is a hash of the share and a random id
// kept in the visitor's cookie - no account, no IP - so one browser votes once per card.
public sealed class BoardCardVote : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public Guid RowId { get; set; }
    public required string VoterHash { get; set; }
}

// A board notification for one person (Boards K9b): a card assigned to them, due tomorrow, or
// overdue. Key makes each one once only - "assigned", or the due date (yyyy-MM-dd) for the due
// kinds, so moving a due date notifies again.
public sealed class BoardNotification : AuditableEntity
{
    public required string Username { get; set; }
    public Guid WikiDatabaseId { get; set; }
    public Guid RowId { get; set; }
    public required string Kind { get; set; }
    public required string Key { get; set; }
    public required string Message { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
    public DateTimeOffset? EmailedAt { get; set; }
    // Recorded so it isn't said later, but never shown: what a board already had on its first
    // look, and cards a person made for themselves.
    public bool Quiet { get; set; }
}

public static class BoardNotificationKinds
{
    public const string Assigned = "assigned";
    public const string DueTomorrow = "due-tomorrow";
    public const string Overdue = "overdue";
    public const string DependencyCleared = "dependency-cleared";
}

public sealed class BoardCardLink : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public Guid RowId { get; set; }
    public required string Kind { get; set; }
    public Guid TargetId { get; set; }
}

public static class SupportTicketStatuses
{
    public const string Open = "Open";
    // Waiting on the contact's own reply, not staff's - distinct from Open so the admin
    // queue can be filtered down to "tickets actually needing a staff response".
    public const string Pending = "Pending";
    public const string Resolved = "Resolved";
    public const string Closed = "Closed";

    public static readonly string[] All = [Open, Pending, Resolved, Closed];
    // A ticket a contact replies to while in either of these gets silently reopened to
    // Open - see SupportTicketService.AddReplyAsync.
    public static readonly string[] Terminal = [Resolved, Closed];
}

public static class SupportTicketPriorities
{
    public const string Low = "Low";
    public const string Normal = "Normal";
    public const string High = "High";
    public const string Urgent = "Urgent";

    public static readonly string[] All = [Low, Normal, High, Urgent];
}

// A contact-facing support thread - the client portal counterpart to the internal-only
// AutomationExecution/ContactActivity logs. Every reply (from either side) is a
// SupportTicketMessage; the ticket row itself only carries thread-level state.
public sealed class SupportTicket : AuditableEntity
{
    public Guid ContactId { get; set; }
    public required string Subject { get; set; }
    public string Status { get; set; } = SupportTicketStatuses.Open;
    public string Priority { get; set; } = SupportTicketPriorities.Normal;
    // Free-text staff username, not a foreign key to AppUser - mirrors AuditableEntity's own
    // CreatedBy/UpdatedBy convention rather than introducing a real FK relationship for what's
    // just a display/filter label. Null means unassigned.
    public string? AssignedToUsername { get; set; }
    public DateTimeOffset? LastRepliedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    // Comma-separated, same raw-string-field convention as AutomationWorkflow.TagsCsv /
    // AutomationWorkflowTemplate.TagsCsv - split with StringSplitOptions.RemoveEmptyEntries |
    // TrimEntries at read time, never normalized into a child table.
    public string TagsCsv { get; set; } = string.Empty;
    // Computed once from Priority at creation time (see SupportTicketService.SlaTargets) - not
    // recomputed if Priority later changes, since a target that moves after the clock starts
    // isn't a meaningful SLA. Null LastRepliedAt-relative "first response" is considered met the
    // moment any Staff message exists. Both are surfaced in the admin inbox and monitored by
    // the one-shot SLA automation sweep; they do not themselves enforce assignment or status.
    public DateTimeOffset? FirstResponseDueAt { get; set; }
    public DateTimeOffset? ResolutionDueAt { get; set; }
    // One-shot sweep markers. Persisted before dispatch so a restart or later sweep cannot
    // repeatedly fire the same breach automation.
    public DateTimeOffset? FirstResponseBreachNotifiedAt { get; set; }
    public DateTimeOffset? ResolutionBreachNotifiedAt { get; set; }
    // Set once by the contact via the client portal, shown once per ticket after it transitions
    // to Resolved (see SupportTicketService.SubmitSatisfactionRatingAsync's validation - not
    // status-gated at the DB level itself, since a later Closed ticket should still keep its
    // rating). 1-5, null means not yet rated.
    public int? SatisfactionRating { get; set; }
    public string? SatisfactionComment { get; set; }
    public ICollection<SupportTicketMessage> Messages { get; set; } = new List<SupportTicketMessage>();
}

public static class SupportTicketAuthorTypes
{
    public const string Contact = "Contact";
    public const string Staff = "Staff";
}

public sealed class SupportTicketMessage : AuditableEntity
{
    public Guid TicketId { get; set; }
    public string AuthorType { get; set; } = SupportTicketAuthorTypes.Staff;
    public required string AuthorName { get; set; }
    public required string Body { get; set; }
    public SupportTicket? Ticket { get; set; }
    public ICollection<SupportTicketAttachment> Attachments { get; set; } = new List<SupportTicketAttachment>();
}

// Stored the same base64-in-DB way as MediaAsset.DataUri, but deliberately has no image-only
// validation - a ticket attachment can be any file type. Unlike /media/{id}, which serves
// public CMS assets inline, attachment content is always served with a forced download
// Content-Disposition (see the /support/attachments/{id} endpoint) regardless of ContentType,
// so a malicious HTML/SVG upload from an untrusted contact can never render inline in a
// browser as stored XSS.
public sealed class SupportTicketAttachment : AuditableEntity
{
    public Guid MessageId { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public required string DataUri { get; set; }
    public long SizeBytes { get; set; }
    public SupportTicketMessage? Message { get; set; }
}

// A saved reply staff can insert into the composer verbatim - standalone, not tied to any one
// ticket (a macro library, not a per-ticket note).
public sealed class SupportTicketCannedResponse : AuditableEntity
{
    public required string Title { get; set; }
    public required string Body { get; set; }
}

// A bookable meeting type ("30-minute intro call") - anonymous visitors book against this at
// GET /book/{Slug}. AvailabilityJson holds a small list of recurring weekly windows
// (BookingAvailabilityWindow, serialized) rather than its own child-entity table, matching
// this codebase's existing convention for small structured blobs (NavMenuJson, BlocksJson)
// that are always read/written as a whole rather than queried row-by-row.
// Times in AvailabilityJson and every Booking.StartsAt/EndsAt are UTC - this app is
// single-tenant/self-hosted for one team, so there's deliberately no per-visitor timezone
// conversion; the admin defines availability in whatever "UTC" means for their own team.
public sealed class BookingType : AuditableEntity
{
    public required string Title { get; set; }
    public required string Slug { get; set; }
    public string Description { get; set; } = string.Empty;
    public int DurationMinutes { get; set; } = 30;
    // Gap enforced after each booked slot before the next one can start.
    public int BufferMinutes { get; set; } = 0;
    // Free-text staff username shown to the visitor and emailed on a new booking - same
    // "display label, not a real FK" convention as SupportTicket.AssignedToUsername.
    public string? OwnerUsername { get; set; }
    public bool IsActive { get; set; } = true;
    // Weekly windows, read as wall-clock times in TimeZoneId.
    public string AvailabilityJson { get; set; } = "[]";
    // IANA zone the availability is written in (e.g. "America/New_York"). Empty means the
    // server's own zone (the TZ setting in docker-compose.yml).
    public string TimeZoneId { get; set; } = string.Empty;
    // How far ahead visitors can book, and how soon (minimum notice).
    public int DaysAhead { get; set; } = 14;
    public int MinNoticeMinutes { get; set; } = 60;
    // Most confirmed bookings on one day (in TimeZoneId); 0 = no limit.
    public int MaxPerDay { get; set; }
}

public sealed record BookingAvailabilityWindow(DayOfWeek DayOfWeek, TimeOnly Start, TimeOnly End);

public static class BookingStatuses
{
    public const string Confirmed = "Confirmed";
    public const string Cancelled = "Cancelled";
}

// A calendar whose busy times hide booking slots: a private iCal address (Google's "secret
// address in iCal format", an iCloud public calendar link, an Outlook published ICS link). It's
// read in the background; the booking pages only ever read the stored busy times.
public sealed class BookingCalendarFeed : AuditableEntity
{
    public required string Name { get; set; }
    // Anyone with the address can read the calendar, so it's kept encrypted; UrlHint is the
    // host alone, for display.
    public required string UrlProtected { get; set; }
    public string UrlHint { get; set; } = string.Empty;
    // Blank applies to every booking type; otherwise only to types with this owner.
    public string? OwnerUsername { get; set; }
    // Most all-day events (birthdays, holidays) aren't meetings, so by default they don't block.
    public bool AllDayEventsBlock { get; set; }
    // The busy times from yesterday to 90 days ahead, as JSON (see BookingCalendarIcs).
    public string BusyJson { get; set; } = "[]";
    public int BusyCount { get; set; }
    // Events whose repeat rule couldn't be worked out, left out of the busy times.
    public int SkippedCount { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
}

// One row: the private feed of confirmed bookings that Google or iCloud can subscribe to.
public sealed class BookingCalendarSettings : AuditableEntity
{
    public string? ExportTokenHash { get; set; }
    public string? ExportTokenProtected { get; set; }
}

// A confirmed (or since-cancelled) slot against a BookingType. ManageTokenHash follows the
// same "mint a random token, store only its SHA-256 hash, hand the raw token to the visitor
// in a link" convention as ClientPortalLoginToken/SentinelPublicShare - the emailed
// "manage/cancel this booking" link is the only place the raw token ever exists outside this
// hash.
public sealed class Booking : AuditableEntity
{
    public Guid BookingTypeId { get; set; }
    // Loosely linked (no FK) - set when the attendee's email matches (or is used to create)
    // a CRM Contact, same convention as every other loose Guid reference in this codebase.
    public Guid? ContactId { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public required string AttendeeName { get; set; }
    public required string AttendeeEmail { get; set; }
    public string Notes { get; set; } = string.Empty;
    public string Status { get; set; } = BookingStatuses.Confirmed;
    // The visitor's IANA zone when they booked, so their emails and manage page show their time.
    public string AttendeeTimeZone { get; set; } = string.Empty;
    public required string ManageTokenHash { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public static class EmailCampaignStatuses
{
    // A Draft campaign never enrolls or sends anything - flipping to Active is what lets
    // EnrollContactAsync accept enrollments and the background sweep start sending them.
    public const string Draft = "Draft";
    public const string Active = "Active";
    // Paused freezes every enrollment's NextSendAt in place (the sweep simply skips a
    // paused campaign's due sends) rather than cancelling them, so resuming picks up
    // exactly where it left off.
    public const string Paused = "Paused";

    public static readonly string[] All = [Draft, Active, Paused];
}

// A drip/nurture sequence a Contact can be enrolled in - EmailCampaign is the header,
// EmailCampaignStep the ordered emails, EmailCampaignEnrollment tracks one contact's progress
// through it, and EmailCampaignSendLog is the audit trail of what was actually sent.
public sealed class EmailCampaign : AuditableEntity
{
    public required string Name { get; set; }
    public string Description { get; set; } = string.Empty;
    public string Status { get; set; } = EmailCampaignStatuses.Draft;
    // Sequence = the original drip campaigns (Steps/Enrollments). ArticleAlerts = "email me when
    // a new article is posted" lists (Subscriptions/ArticleAnnouncements), configured through
    // ArticleAlertSettingsJson - see ArticleAlertService.
    public string Kind { get; set; } = EmailCampaignKinds.Sequence;
    public string ArticleAlertSettingsJson { get; set; } = "{}";
    // ArticleAlerts only: when the campaign was last switched to Active. Only articles that go
    // live after this are announced, so activating a list never emails the back catalog.
    public DateTimeOffset? ActivatedAt { get; set; }
    public ICollection<EmailCampaignStep> Steps { get; set; } = new List<EmailCampaignStep>();
}

public static class EmailCampaignKinds
{
    public const string Sequence = "Sequence";
    public const string ArticleAlerts = "ArticleAlerts";
}

public static class EmailCampaignSubscriptionStatuses
{
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Unsubscribed = "Unsubscribed";
}

// One person's subscription to an ArticleAlerts campaign, double opt-in: Pending until they click
// the confirmation link, and only Confirmed subscriptions are ever sent alerts. The consent
// fields are the evidence of what they agreed to and where.
public sealed class EmailCampaignSubscription : AuditableEntity
{
    public Guid CampaignId { get; set; }
    public Guid ContactId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string Status { get; set; } = EmailCampaignSubscriptionStatuses.Pending;
    public DateTimeOffset? ConfirmationSentAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public DateTimeOffset? UnsubscribedAt { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string ConsentText { get; set; } = string.Empty;
}

public static class ArticleAnnouncementStatuses
{
    public const string Scheduled = "Scheduled";
    public const string Sending = "Sending";
    public const string Sent = "Sent";
    // The article was no longer live when its grace period ended (unpublished/trashed/rescheduled).
    public const string Skipped = "Skipped";
}

// "Article X is being announced to campaign Y" - unique per (campaign, article), so an article is
// announced at most once even across restarts. DueAt = went-live time + the grace period.
public sealed class ArticleAnnouncement : AuditableEntity
{
    public Guid CampaignId { get; set; }
    public Guid ArticleId { get; set; }
    public string ArticleTitle { get; set; } = string.Empty;
    public string Status { get; set; } = ArticleAnnouncementStatuses.Scheduled;
    public DateTimeOffset DueAt { get; set; }
    public long DueAtUnixSeconds { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int RecipientCount { get; set; }
    public int DeliveredCount { get; set; }
    public int FailedCount { get; set; }
}

// One recipient of one announcement - unique per (announcement, subscription), so a delivered
// email is never re-sent and a failed one can be retried.
public sealed class ArticleAnnouncementDelivery : AuditableEntity
{
    public Guid AnnouncementId { get; set; }
    public Guid SubscriptionId { get; set; }
    public bool Succeeded { get; set; }
    public int Attempts { get; set; }
    public string LastError { get; set; } = string.Empty;
    public DateTimeOffset? DeliveredAt { get; set; }
}

public sealed class EmailCampaignStep : AuditableEntity
{
    public Guid CampaignId { get; set; }
    public int StepOrder { get; set; }
    public required string Subject { get; set; }
    // Plain text with {{FirstName}}/{{FullName}} tokens - not the structured-block editor
    // WikiPage/CmsPage use, since a campaign step is a single short email, not a document.
    public string Body { get; set; } = string.Empty;
    // Days after the PREVIOUS step (or after enrollment, for step 1) before this step sends.
    public int DelayDays { get; set; }
    public EmailCampaign? Campaign { get; set; }
}

public static class EmailCampaignEnrollmentStatuses
{
    public const string Active = "Active";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";
    // The contact left this one campaign via its unsubscribe link; blocks re-enrollment in it.
    public const string Unsubscribed = "Unsubscribed";
}

public sealed class EmailCampaignEnrollment : AuditableEntity
{
    public Guid CampaignId { get; set; }
    public Guid ContactId { get; set; }
    public string Status { get; set; } = EmailCampaignEnrollmentStatuses.Active;
    // Index into the campaign's ordered Steps of the NEXT step to send - not yet sent.
    public int NextStepIndex { get; set; }
    public DateTimeOffset? NextSendAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class EmailCampaignSendLog : AuditableEntity
{
    public Guid EnrollmentId { get; set; }
    public Guid StepId { get; set; }
    public bool Succeeded { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}

public static class SeoAuditContentTypes
{
    public const string Article = "Article";
    public const string CmsPage = "CmsPage";
}

// A point-in-time SEO/AI-search-readiness audit of one Article or CmsPage - loosely linked
// (no FK) to ContentId, same convention as every other loose Guid reference in this codebase,
// since an audited page can be deleted without needing its history deleted in lockstep.
// FindingsJson is the full deterministic checklist (see SeoAuditFinding); AiModel/AiSummary
// are null/empty when the AI-era readiness pass was skipped or unavailable, so a run always
// records at least the deterministic result even without a working Ollama connection.
public sealed class SeoAuditRun : AuditableEntity
{
    public required string ContentType { get; set; }
    public Guid ContentId { get; set; }
    public int Score { get; set; }
    public string FindingsJson { get; set; } = "[]";
    public string? AiModel { get; set; }
    public string AiSummary { get; set; } = string.Empty;
    public string AiSuggestionsJson { get; set; } = "[]";
}

// A translated copy of one Article or CmsPage, for one language. Loosely linked via
// ContentType+ContentId (same shape as SeoAuditRun) rather than an FK, so it works across two
// unrelated content tables without either of them knowing localization exists. Unlike
// SeoAuditRun this is a live, unique-per-(content,language) record rather than a run history -
// generating a new AI draft or saving an edit overwrites the existing row for that language.
public sealed class ContentLocalization : AuditableEntity
{
    public required string ContentType { get; set; }
    public Guid ContentId { get; set; }
    // BCP-47-ish code, e.g. "es", "fr", "pt-BR" - not validated against a fixed list.
    public required string LanguageCode { get; set; }
    public string Title { get; set; } = string.Empty;
    // Translated BodyMarkdown for an Article, or a translated copy of BlocksJson for a CmsPage.
    public string Body { get; set; } = string.Empty;
    public string? MetaDescription { get; set; }
    public string Status { get; set; } = ContentLocalizationStatuses.Draft;
    public bool IsAiGenerated { get; set; }
    public string? AiModel { get; set; }
}

public static class ContentLocalizationStatuses
{
    public const string Draft = "Draft";
    public const string Published = "Published";
}

public sealed class WikiPage : AuditableEntity
{
    public required string Title { get; set; }
    public required string Slug { get; set; }
    // Superseded by BlocksJson (see below) - kept only so the one-time startup backfill
    // (WikiMarkdownBackfillService) has something to read from. Safe to drop in a later
    // migration once every environment has actually run that backfill at least once.
    public string Markdown { get; set; } = string.Empty;
    public string BlocksJson { get; set; } = "[]";
    // Application-managed optimistic concurrency token for authored page content. SQLite
    // has no SQL Server-style rowversion, so every content writer increments this integer.
    public long ContentVersion { get; set; } = 1;
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    // "Also known as" names, one per line (WikiPageAliases): [[links]], link autocomplete and
    // search match them as well as the title.
    public string Aliases { get; set; } = string.Empty;
    // Meeting notes (Sentinel item 28): the CRM contact and/or calendar booking a note is about.
    // A note linked to a booking also gets the booking's contact. Shown in the contact's History.
    public Guid? LinkedContactId { get; set; }
    public Guid? LinkedBookingId { get; set; }
    public int SortOrder { get; set; }
    public Guid? ParentWikiPageId { get; set; }
    // E-001 workspaces (03-12-26): read on a root page only - a sub-page belongs to its root's
    // workspace. Null means the root owner's personal workspace.
    public Guid? WorkspaceId { get; set; }
    // Null for pages authored directly in this app. Set on the page's first Notion sync and
    // used thereafter for upsert-by-external-id reconciliation - see NotionSyncService.
    public string? NotionId { get; set; }
    // Set when a synced page is archived/trashed/no longer returned by Notion; a soft flag,
    // not a delete, so nothing locally derived from the page (links, revisions) is lost.
    public DateTimeOffset? NotionArchivedAt { get; set; }
    // Remote edit watermark from the last successful content import. When Notion returns
    // the same last_edited_time on a later search, the expensive block/comment walk is skipped.
    public DateTimeOffset? NotionLastEditedAt { get; set; }
    // Stable identity parsed from a Notion Markdown/CSV/HTML workspace export. Kept separate
    // from NotionId so archive restores can reconcile records without being archived by the
    // live API connector when an export-only page is not visible to that integration.
    public string? NotionExportId { get; set; }
    // Local, user-initiated soft-delete - distinct from NotionArchivedAt above, which reflects
    // the *remote* Notion page's own archived state. A page can be trashed here without ever
    // having touched Notion at all.
    public DateTimeOffset? TrashedAt { get; set; }
    // Marks a page as owned/managed by an app feature rather than freely authored - e.g.
    // QuickNoteService's "quick-notes" root folder, found by this stable key rather than by
    // title (titles are user-editable and not unique). Null for every ordinary page. A second
    // system feature would pick its own distinct key; this is not an enum because the set of
    // system-managed pages is expected to grow one feature at a time, not be fixed up front.
    public string? SystemKey { get; set; }
    // Per-page presentation preferences (Notion's own page "•••" style menu equivalent) -
    // content-neutral, so they deliberately don't touch ContentVersion/BlocksJson or mint a
    // revision snapshot when changed. Null FontStyle means "use the default sans font".
    public bool IsFullWidth { get; set; }
    public string? FontStyle { get; set; }
    // F-232 / F-235 / F-236 (03-12-26): more of the page's own style menu - smaller text, the
    // per-block comment buttons hidden, and a floating outline of its headings.
    public bool IsSmallText { get; set; }
    public bool HideDiscussions { get; set; }
    public bool ShowOutline { get; set; }
    // F-400 (03-12-26): archived pages (and everything under them) leave the sidebar but stay
    // searchable, linkable and openable, unlike Trash.
    public DateTimeOffset? ArchivedAt { get; set; }
    // Page verification (SentinelPageVerificationService): who answers for the page, and who
    // last confirmed it's accurate until when. Times are Unix seconds because SQLite can't
    // compare DateTimeOffset in a query, and the lapse sweep filters on VerifiedUntilUnix.
    // VerificationLapseNotifiedUnix makes the "verification expired" bell fire once per lapse.
    public string? OwnerUsername { get; set; }
    public string? VerifiedBy { get; set; }
    public long? VerifiedAtUnix { get; set; }
    public long? VerifiedUntilUnix { get; set; }
    public long? VerificationLapseNotifiedUnix { get; set; }
    // Page lock (Sentinel page-lock plan): while locked, BlocksJson is "[]" and Markdown empty, and
    // the real content lives only in LockedContentProtected (ASP.NET Data Protection), readable
    // through ISentinelPageLockService by the person who locked it after Touch ID / passkey / PIN.
    // Any reader that doesn't go through the lock service therefore sees an empty page.
    public string? LockedBy { get; set; }
    public long? LockedAtUnix { get; set; }
    public string? LockedContentProtected { get; set; }
    // Edit lock ("Lock editing" in the Sentinel toolbar, 19-10-26): unlike the page lock above it
    // hides nothing - the page stays readable, but its editor is read-only until someone with
    // edit access unlocks it. Set only through IWikiService.SetEditLockAsync, so no ordinary
    // save (autosave, automations, AI cleanup) can clear it by accident.
    public string? EditLockedBy { get; set; }
    public long? EditLockedAtUnix { get; set; }
    public ICollection<WikiPageRevision> Revisions { get; set; } = new List<WikiPageRevision>();
}

// Bounded DB-snapshot history, mirroring CmsPageRevision/PageRevisionService exactly
// (same MaxRevisionsPerPage trim-on-save pattern) - replaces the old git-commit-per-save
// model now that page content is structured blocks rather than a single Markdown string.
public sealed class WikiPageRevision : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public int RevisionNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string BlocksJson { get; set; } = "[]";
    // Set (and BlocksJson "[]") while the page is locked - see WikiPage.LockedContentProtected.
    public string? ContentProtected { get; set; }
    public string Label { get; set; } = string.Empty;
    public WikiPage? WikiPage { get; set; }
}

// Shared canonical content for Notion-style "synced blocks". A synced block instance is just
// an ordinary WikiBlock (Type = WikiBlockTypes.SyncedBlock) whose Props["sourceId"] points at
// one of these rows instead of carrying its own RichText - every instance re-hydrates from the
// row on read (WikiService.GetPageAsync) and every edit to any instance overwrites the row on
// save (WikiService.SavePageAsync), so instances never fork. Duplicating a block or a whole
// page preserves the Props (and therefore the shared sourceId), which is how a second instance
// normally comes into being.
public sealed class WikiSyncedBlockSource : AuditableEntity
{
    public string RichTextJson { get; set; } = "[]";
    public Guid? OriginWikiPageId { get; set; }
}

// Durable page-content snapshot used to create new Sentinel pages. Templates deliberately
// do not retain a foreign key to their source page so deleting or reorganizing that page
// cannot invalidate a reusable workspace template.
public sealed class SentinelPageTemplate : AuditableEntity
{
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string PageTitle { get; set; }
    public string BlocksJson { get; set; } = "[]";
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    // At most one template has this set: new daily notes start from it (DailyNoteService).
    public bool UseForDailyNotes { get; set; }
}

// Durable snapshot of a reusable group of Sentinel blocks. Materializing a template always
// assigns fresh block identities so discussions, revisions, and concurrent edits remain
// isolated from both the source page and every other insertion.
public sealed class SentinelBlockTemplate : AuditableEntity
{
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public string BlocksJson { get; set; } = "[]";
}

// Durable, source-independent snapshot of an entire Sentinel database. The JSON contains
// its properties, rows (including page blocks), and views; materialization always remaps
// every internal identity so a template instance can evolve independently of its source.
public sealed class SentinelDatabaseTemplate : AuditableEntity
{
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string DatabaseTitle { get; set; }
    public string? Icon { get; set; }
    public string SnapshotJson { get; set; } = "{}";
}

// Per-user workspace navigation state. TargetId is deliberately polymorphic (page or
// database), so there is no database FK; stale entries are pruned when the state is read.
public sealed class SentinelNavigationEntry : AuditableEntity
{
    public required string Username { get; set; }
    public Guid TargetId { get; set; }
    public bool IsDatabase { get; set; }
    public bool IsFavorite { get; set; }
    public DateTimeOffset LastOpenedAt { get; set; }
}

// A saved search targets a query string, not a page/database id, so it doesn't fit
// SentinelNavigationEntry's TargetId/IsDatabase shape above.
public sealed class SentinelSavedSearch : AuditableEntity
{
    public required string Username { get; set; }
    public required string Query { get; set; }
}

// Per-user favorited Overwatch camera. Unlike SentinelNavigationEntry's TargetId (which
// re-resolves live against this app's own DB), a CameraFeed isn't a database entity at all -
// it's a live, provider-composed value projected fresh on every bounding-box query (see
// CameraDirectoryService), and no provider supports "look up one camera by id" - so a favorite
// has to snapshot what's needed to reopen the feed directly. StreamKind is stored as its raw
// string (not GwsBusinessSuite.Application.CameraIntel.CameraStreamKind) because Domain must not
// depend on Application - the Web project maps between them.
public sealed class CameraFavorite : AuditableEntity
{
    public required string Username { get; set; }
    public required string CameraId { get; set; }
    public required string Name { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public required string StreamUrl { get; set; }
    public required string StreamKind { get; set; }
    public required string SourceName { get; set; }
    public required string SourceAttributionUrl { get; set; }
}

// A camera source's terms review (19-11-26, camera availability plan): Claude drafts what each
// source's terms say (CameraSourceDrafts); Grant confirms after reading them, and can switch a
// source off when its terms change.
public sealed class CameraSourceReview : AuditableEntity
{
    public required string SourceName { get; set; }
    public string? ConfirmedBy { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public bool IsOff { get; set; }
    public string? Note { get; set; }
}

public sealed class SentinelDiscussion : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public Guid? BlockId { get; set; }
    public string? AnchorText { get; set; }
    public int? AnchorStart { get; set; }
    public int? AnchorEnd { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public WikiPage? WikiPage { get; set; }
    public ICollection<SentinelDiscussionComment> Comments { get; set; } = new List<SentinelDiscussionComment>();
}

public sealed class SentinelDiscussionComment : AuditableEntity
{
    public Guid SentinelDiscussionId { get; set; }
    public Guid? ParentCommentId { get; set; }
    public string Body { get; set; } = string.Empty;
    public SentinelDiscussion? Discussion { get; set; }
    public SentinelDiscussionComment? ParentComment { get; set; }
    public ICollection<SentinelDiscussionReaction> Reactions { get; set; } = new List<SentinelDiscussionReaction>();
    public string? NotionId { get; set; }
}

public sealed class SentinelDiscussionReaction : AuditableEntity
{
    public Guid SentinelDiscussionCommentId { get; set; }
    public required string Username { get; set; }
    public required string Emoji { get; set; }
    public SentinelDiscussionComment? Comment { get; set; }
}

// Suggested edits to a Sentinel page (item 24): one row per submitted suggestion, holding its
// block-level changes (insert / replace / delete) and each change's own status, so a reviewer
// can accept some and reject others. See SentinelSuggestions.
public sealed class SentinelPageSuggestion : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public string Note { get; set; } = string.Empty;
    public string ChangesJson { get; set; } = "[]";
    // open (some changes pending) / closed (every change accepted or rejected) / withdrawn.
    public string Status { get; set; } = "open";
    // The page's ContentVersion the suggestion was made against.
    public long BaseContentVersion { get; set; }
    // Unix seconds - SQLite can't order by DateTimeOffset.
    public long CreatedAtUnix { get; set; }
}

// Web clipper token (Sentinel item 8): lets that user's browser extension save clips into
// Sentinel and nothing else. Only the SHA-256 hash is stored; the token is shown once.
public sealed class SentinelClipToken : AuditableEntity
{
    public required string Username { get; set; }
    public required string Name { get; set; }
    // First characters of the token, shown so the user can tell tokens apart.
    public required string Prefix { get; set; }
    public required string TokenHash { get; set; }
    public long? LastUsedAtUnix { get; set; }
    public long? RevokedAtUnix { get; set; }
}

// Email into Sentinel (item 29): the one mailbox Sentinel polls over IMAP. The password (an app
// password) is stored protected with ISecretProtector, never in plain text.
public sealed class SentinelMailboxSettings : AuditableEntity
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "imap.gmail.com";
    public int Port { get; set; } = 993;
    public string Username { get; set; } = string.Empty;
    public string PasswordProtected { get; set; } = string.Empty;
    public string Folder { get; set; } = "INBOX";
    // The receiving server's name in Authentication-Results; only its verdict is trusted.
    public string AuthServId { get; set; } = "mx.google.com";
    public long? LastPollUnix { get; set; }
    public long? LastSuccessUnix { get; set; }
    public string? LastError { get; set; }
}

// The support mailbox (email-to-ticket): same shape as SentinelMailboxSettings, its own mailbox.
public sealed class SupportMailboxSettings : AuditableEntity
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "imap.gmail.com";
    public int Port { get; set; } = 993;
    public string Username { get; set; } = string.Empty;
    public string PasswordProtected { get; set; } = string.Empty;
    public string Folder { get; set; } = "INBOX";
    public string AuthServId { get; set; } = "mx.google.com";
    public long? LastPollUnix { get; set; }
    public long? LastSuccessUnix { get; set; }
    public string? LastError { get; set; }
}

// The app's own mail account (31-10-26), set in Settings > Email instead of .env. While enabled,
// every email the app sends goes out through it. The password (an app password) is stored
// protected with ISecretProtector, never in plain text.
public sealed class MailServerSettings : AuditableEntity
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string Security { get; set; } = "StartTls";
    public string Username { get; set; } = string.Empty;
    public string PasswordProtected { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
}

// Mail (/admin/mail, 31-10-26): one person's own mailbox, read live from it. Provider "google"
// keeps its Google sign-in (TokenProtected: the token JSON, protected with ISecretProtector) on
// this row, where only its owner's Mail reads it - not among the Automation credentials every
// admin can use. CredentialId is the first version's credential, moved here on first use.
// "imap" signs in to ImapHost/SmtpHost with an app password stored protected.
public sealed class MailAccount : AuditableEntity
{
    public required string Username { get; set; }
    public string Provider { get; set; } = "imap";
    public string Address { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public Guid? CredentialId { get; set; }
    public string TokenProtected { get; set; } = string.Empty;
    public string ImapHost { get; set; } = string.Empty;
    public int ImapPort { get; set; } = 993;
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public string SmtpSecurity { get; set; } = "StartTls";
    public string LoginUsername { get; set; } = string.Empty;
    public string PasswordProtected { get; set; } = string.Empty;
    // Plain text by design: it is the person's reusable sign-off, not a credential. It is appended
    // to outgoing drafts in the browser and never sent to a model or another mailbox.
    public string Signature { get; set; } = string.Empty;
    public DateTimeOffset? LastUsedAt { get; set; }
    public string? LastError { get; set; }
}

// GWS's inbox tab for one message, kept only when it isn't simply the rules' sure answer (Mail tabs,
// 21-11-26): the rules weren't sure ("unclear", waiting for SentinelGPT, with the sender and subject it
// reads), SentinelGPT decided ("ai"), or the person moved it ("you"). MessageKey: the Message-ID header,
// lowercased, or the provider's id when there is none. No bodies.
public sealed class MailMessageTab : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string MessageKey { get; set; }
    public required string TabKey { get; set; }
    public string Source { get; set; } = MailTabSources.Unclear;
    public string Reason { get; set; } = string.Empty;
    public string Sender { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
}

public static class MailTabSources
{
    public const string Unclear = "unclear";
    public const string Ai = "ai";
    public const string You = "you";
    public const string Rule = "rule";
}

// A mail rule (Mail phase 6, 21-11-26): conditions and actions as JSON (MailRuleCondition /
// MailRuleAction lists), run on new inbox mail in Order.
public sealed class MailRule : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string Username { get; set; }
    public required string Name { get; set; }
    public bool Enabled { get; set; } = true;
    public bool MatchAll { get; set; } = true;
    public string ConditionsJson { get; set; } = "[]";
    public string ActionsJson { get; set; } = "[]";
    public int Order { get; set; }
}

// An inbox message the rules have already looked at (its MessageKey), so each is handled once. The
// first pass on a mailbox only records what's there: rules act on mail that arrives after.
public sealed class MailRuleSeen : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string MessageKey { get; set; }
}

// A message waiting to be sent (22-11-26). Its body and attachments remain in the mailbox's own
// Drafts folder; GWS keeps only the provider draft id and enough metadata to show/manage the queue.
public sealed class MailScheduledSend : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string Username { get; set; }
    public required string DraftId { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Recipients { get; set; } = string.Empty;
    public long DueUnix { get; set; }
    public long NextAttemptUnix { get; set; }
    public int AttemptCount { get; set; }
    public string LastError { get; set; } = string.Empty;
}

// Snoozed inbox mail is archived at its provider and restored with that provider's undo token.
// Subject/sender are display metadata only; no message body is stored.
public sealed class MailSnooze : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string Username { get; set; }
    public required string UndoJson { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Sender { get; set; } = string.Empty;
    public int MessageCount { get; set; }
    public long WakeUnix { get; set; }
    public long NextAttemptUnix { get; set; }
    public int AttemptCount { get; set; }
    public string LastError { get; set; } = string.Empty;
}

// A sender the person moved to a tab: their mail goes to that tab from then on (Mail tabs, 21-11-26).
public sealed class MailSenderTab : AuditableEntity
{
    public Guid AccountId { get; set; }
    public required string Sender { get; set; }
    public required string TabKey { get; set; }
}

// One row per message the support poller handled (created a ticket, added a reply, or skipped
// it with a reason); also what stops a message being processed twice.
public sealed class SupportInboundEmail : AuditableEntity
{
    public required string MessageId { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    // created / replied / skipped / failed
    public required string Status { get; set; }
    public string? Reason { get; set; }
    public Guid? TicketId { get; set; }
    public long ProcessedAtUnix { get; set; }
}

// One row per message the poller has handled, imported or not - the log admins see, and how a
// message is never imported twice.
public sealed class SentinelInboundEmail : AuditableEntity
{
    public required string MessageId { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    // imported / rejected / failed
    public required string Status { get; set; }
    public string? Reason { get; set; }
    public string? Username { get; set; }
    public Guid? WikiPageId { get; set; }
    public int AttachmentCount { get; set; }
    public long ProcessedAtUnix { get; set; }
}

// Typed pages (Sentinel item 11, "supertags"): a page type defines fields; any page given the
// type gains those fields, and the type lists its pages like a database. FieldsJson holds the
// field definitions (SentinelPageTypes), validated on save.
public sealed class SentinelPageType : AuditableEntity
{
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public string Icon { get; set; } = "🏷️";
    public string Description { get; set; } = string.Empty;
    public string FieldsJson { get; set; } = "[]";
}

// A page having a type, with its values for that type's fields (field id -> normalized value).
public sealed class SentinelPageTypeAssignment : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public Guid PageTypeId { get; set; }
    public string ValuesJson { get; set; } = "{}";
}

// Pages a user keeps a copy of in the Mac app for reading offline (Sentinel item 12).
public sealed class SentinelOfflinePage : AuditableEntity
{
    public required string Username { get; set; }
    public Guid WikiPageId { get; set; }
}

// An unlock of a person's locked pages for one sign-in session (the "sid" claim), for 15 minutes.
public sealed class SentinelUnlockGrant : AuditableEntity
{
    public required string Username { get; set; }
    public required string SessionId { get; set; }
    // pin / passkey / device
    public required string Method { get; set; }
    public long CreatedAtUnix { get; set; }
    public long ExpiresAtUnix { get; set; }
}

// A person's page-lock PIN (hashed) and its attempt limit.
public sealed class SentinelLockPin : AuditableEntity
{
    public required string Username { get; set; }
    public required string PinHash { get; set; }
    public int FailedCount { get; set; }
    public long? FailureWindowStartUnix { get; set; }
    public long? LockedUntilUnix { get; set; }
}

// A WebAuthn passkey (Touch ID on a Mac in Safari/Chrome, an iPhone, ...) registered for unlocking.
public sealed class SentinelPasskey : AuditableEntity
{
    public required string Username { get; set; }
    public required string Name { get; set; }
    // base64url credential id.
    public required string CredentialId { get; set; }
    public required byte[] PublicKey { get; set; }
    public uint SignCount { get; set; }
    public Guid AaGuid { get; set; }
    public long CreatedAtUnix { get; set; }
    public long? LastUsedAtUnix { get; set; }
}

// A Mac app's Touch ID key: P-256 public key (SubjectPublicKeyInfo); the private key stays on the
// Mac (Secure Enclave when available, else a key file only released after Touch ID).
public sealed class SentinelDeviceKey : AuditableEntity
{
    public required string Username { get; set; }
    public required string Name { get; set; }
    public required byte[] PublicKeySpki { get; set; }
    // secure-enclave / file
    public required string Storage { get; set; }
    public long CreatedAtUnix { get; set; }
    public long? LastUsedAtUnix { get; set; }
    public long? RevokedAtUnix { get; set; }
}

public sealed class SentinelNotification : AuditableEntity
{
    public required string Username { get; set; }
    public required string Kind { get; set; }
    public Guid WikiPageId { get; set; }
    public Guid? SentinelDiscussionId { get; set; }
    public Guid? SentinelDiscussionCommentId { get; set; }
    // The block the notification is about (e.g. a date reminder), so opening it can scroll there.
    public Guid? WikiBlockId { get; set; }
    public required string Message { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

// A reminder on a date mention in a Sentinel page (SentinelReminderService). Times are Unix
// seconds so the minute sweep can query them in SQLite. SentUnix and CancelledUnix make a
// reminder fire at most once; a reminder that can't be delivered (page gone, access lost) is
// cancelled rather than sent.
public sealed class PageReminder : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public Guid WikiBlockId { get; set; }
    public required string OwnerUsername { get; set; }
    // What the chip says, e.g. "16-10-26 15:00", for the notification text.
    public required string Label { get; set; }
    public long DueUnix { get; set; }
    public long? SentUnix { get; set; }
    public long? CancelledUnix { get; set; }
}

public static class SentinelWorkspaceRoles
{
    public const string Owner = "owner";
    public const string Member = "member";
    // F-291 / F-126 (03-12-26): someone from outside the team - can be given View or Comment on
    // the workspace's pages, never Edit or Full access.
    public const string Guest = "guest";
}

public static class SentinelAccessLevels
{
    public const string View = "view";
    public const string Comment = "comment";
    public const string Edit = "edit";
    public const string FullAccess = "fullAccess";
}

public sealed class SentinelWorkspaceMember : AuditableEntity
{
    public required string Username { get; set; }
    public string Role { get; set; } = SentinelWorkspaceRoles.Member;
}

// E-001 (03-12-26, Grant): a named area for content and members. Everyone has one personal
// workspace (IsPersonal) and can create more. Membership never shows content by itself: a member
// still needs the page shared with them, and a share opens nothing without membership. The owner
// alone adds and removes members.
public sealed class SentinelWorkspace : AuditableEntity
{
    public const int MaxNameLength = 80;
    public required string Name { get; set; }
    public string? Icon { get; set; }
    public required string OwnerUsername { get; set; }
    public bool IsPersonal { get; set; }
}

public sealed class SentinelWorkspaceMembership : AuditableEntity
{
    public Guid WorkspaceId { get; set; }
    public required string Username { get; set; }
    public string Role { get; set; } = SentinelWorkspaceRoles.Member;
    // The workspace a person opened last is the one Sentinel opens next time.
    public DateTimeOffset? LastOpenedAt { get; set; }
}

// F-295 request access (03-12-26): someone who can't open a page or database asks for it; whoever
// manages its sharing approves (choosing the level) or declines.
public sealed class SentinelAccessRequest : AuditableEntity
{
    public const int MaxMessageLength = 500;
    public Guid TargetId { get; set; }
    public bool IsDatabase { get; set; }
    public required string Requester { get; set; }
    public string? Message { get; set; }
    public string Status { get; set; } = SentinelAccessRequestStatuses.Pending;
    public string? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public static class SentinelAccessRequestStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Declined = "declined";
}

// What someone looked at of another person's Sentinel (12-12-26, Grant): "user A gets to see
// exactly what user B looks at". One row per look, kept for a year; only the owner reads them.
public sealed class SentinelAccessLogEntry : AuditableEntity
{
    public const int MaxTitleLength = 300;
    public required string Owner { get; set; }
    public required string Viewer { get; set; }
    public Guid TargetId { get; set; }
    public bool IsDatabase { get; set; }
    public string Title { get; set; } = string.Empty;
    public required string Action { get; set; }
}

public sealed class SentinelResourcePermission : AuditableEntity
{
    public Guid TargetId { get; set; }
    public bool IsDatabase { get; set; }
    public required string Username { get; set; }
    public string AccessLevel { get; set; } = SentinelAccessLevels.View;
}

public sealed class SentinelPublicShare : AuditableEntity
{
    public Guid TargetId { get; set; }
    public bool IsDatabase { get; set; }
    // A third target kind alongside page (both false) and database (IsDatabase=true) - a
    // read-only automation status/report page (Part 4.10), reusing this same token/password/
    // expiry/revoke infrastructure rather than building a parallel share mechanism.
    public bool IsAutomationWorkflow { get; set; }
    // Page shares only: publish the page's sub-pages too, as a small site with a sidebar and
    // search (Sentinel item 30, SentinelPublishedSite). SiteTitle names the site; null = page title.
    public bool IncludeSubpages { get; set; }
    public string? SiteTitle { get; set; }
    // Database shares only: a public form (Sentinel item 32) for this Form view. Such a link
    // only ever opens the form at /sentinel/form/{token}, never the database's rows.
    public Guid? FormViewId { get; set; }
    // Database shares only: a board's public roadmap (Boards K8e). Such a link only ever opens
    // /roadmap/{token} - the columns and card fields the board chose - never the database's rows.
    public bool IsRoadmap { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool AllowSearchIndexing { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    // Both null means no password gate. Salted (unlike TokenHash, which hashes an
    // already-high-entropy random token) because a share password is user-chosen and
    // low-entropy, so a bare SHA-256 would be rainbow-table-able.
    public string? PasswordSalt { get; set; }
    public string? PasswordHash { get; set; }
    // Lockout against brute-forcing a user-chosen password on this anonymous, unauthenticated
    // endpoint. FailedPasswordAttempts resets to 0 on a correct guess or once a lockout is
    // applied; PasswordLockedUntil blocks all further attempts (right or wrong) until it lapses.
    public int FailedPasswordAttempts { get; set; }
    public DateTimeOffset? PasswordLockedUntil { get; set; }
    // Incremented once per actual content view (after any password gate is cleared), not per
    // token resolution - so a wrong password guess or a bare metadata check never counts.
    public int ViewCount { get; set; }
    public DateTimeOffset? LastAccessedAt { get; set; }
}

public sealed class SentinelPresenceLease : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public required string Username { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }

    // SQLite/EF Core can't translate a server-side range filter on a DateTimeOffset column -
    // this shadow column lets ListAsync bound both its page-scoped query and its expired-lease
    // sweep to real, indexed SQL WHERE clauses instead of materializing every presence lease
    // across the entire workspace on every single poll of every page.
    public long LastSeenAtUnixSeconds { get; set; }
}

public static class SentinelAiRunStatuses
{
    public const string Completed = "completed";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    // A tool-calling-loop write proposal (see SentinelAiService.ProposeSetDatabaseRowPropertyAsync)
    // awaiting human confirmation - distinct from Approved/Rejected, which are the unrelated
    // "teach SentinelGPT from this answer" learning-memory review states on a completed chat
    // turn (SentinelAiPanel.razor's Approve/Reject buttons). Resolved via
    // ISentinelAiService.ResolvePendingToolActionAsync into either Completed (executed) or
    // Cancelled (declined) - never Approved/Rejected, to avoid colliding with that separate flow.
    public const string Pending = "pending";
    public const string Cancelled = "cancelled";
}

// One question asked of the workspace ("Ask the workspace", Sentinel item 2), kept so questions
// the workspace couldn't answer can be grouped into knowledge gaps (item 23). Unix seconds, as
// SQLite can't order DateTimeOffset.
// A tag on a page (Sentinel item 21): "#client/acme" written in the page's text (IsManual false,
// re-synced on every save) or added in the page's tag field (IsManual true). Lowercase, nested
// with "/".
public sealed class PageTag : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public required string Tag { get; set; }
    public bool IsManual { get; set; }
}

// A page being opened (Sentinel item 22), at most one per user per page per half hour.
public sealed class PageView : AuditableEntity
{
    public Guid WikiPageId { get; set; }
    public required string Username { get; set; }
    public long ViewedUnix { get; set; }
}

public sealed class SentinelQuestion : AuditableEntity
{
    public required string Username { get; set; }
    public required string Question { get; set; }
    // The key words searched for, space-separated - what knowledge-gap grouping compares.
    public string Terms { get; set; } = string.Empty;
    public bool NotFound { get; set; }
    // Answered, but the model cited none of its sources.
    public bool Uncited { get; set; }
    public int SourceCount { get; set; }
    public int TopScore { get; set; }
    // [{ "id": "...", "isDatabase": false, "title": "...", "cited": true }]
    public string SourcesJson { get; set; } = "[]";
    // "local" (the asker's own Ollama) or "server".
    public string AnsweredBy { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public long AskedUnix { get; set; }
    // Set when someone writes the page for this knowledge gap (item 23), so it stops listing.
    public long? ResolvedUnix { get; set; }
}

public sealed class SentinelAiRun : AuditableEntity
{
    public Guid ConversationId { get; set; }
    public Guid? WikiPageId { get; set; }
    public required string Action { get; set; }
    public string Instruction { get; set; } = string.Empty;
    public string Output { get; set; } = string.Empty;
    public string Status { get; set; } = SentinelAiRunStatuses.Completed;
    public string Model { get; set; } = string.Empty;
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }
    // JSON array of SentinelAiCitation (TargetId, IsDatabase, Title) - the workspace search
    // results actually folded into this run's grounding context, so a reviewer can see what
    // the answer is (and isn't) backed by. A lightweight JSON column rather than a child
    // table, same tier of complexity as AutomationNode.ParametersJson.
    public string CitationsJson { get; set; } = "[]";
    // Set only when Status == Pending: the exact tool call to execute if a human confirms it,
    // captured at proposal time so confirmation always executes precisely what was previewed
    // rather than re-deriving it from a later model turn. Null once resolved (Completed/Cancelled).
    public string? PendingToolName { get; set; }
    public string? PendingToolArgumentsJson { get; set; }
}

// One thing SentinelGPT's agent did, or proposes to do, in a chat (30-10-26): what the chat's
// "working set" lists back to the model ("the to-do list you made" -> its id) and what Undo and
// Confirm act on. ArgumentsJson is the exact tool call, so a Confirm runs precisely what was shown.
public sealed class SentinelAgentAction : AuditableEntity
{
    public Guid ConversationId { get; set; }
    public required string Tool { get; set; }
    public string ArgumentsJson { get; set; } = "{}";
    public string Status { get; set; } = SentinelAgentActionStatuses.Done;
    // One line for the person: "Created to-do list 'Droplet clean-up' with 3 tasks".
    public string Summary { get; set; } = string.Empty;
    // What it touched: a kind (sentinel-page, board, board-card, site-page), its id, its title then.
    public string? ObjectKind { get; set; }
    public string? ObjectId { get; set; }
    public string? ObjectTitle { get; set; }
    public string? Link { get; set; }
    // What the tool needs to reverse it; null when it can't be undone.
    public string? UndoJson { get; set; }
}

public static class SentinelAgentActionStatuses
{
    public const string Done = "done";
    public const string AwaitingConfirm = "awaiting-confirm";
    public const string Declined = "declined";
    public const string Undone = "undone";
    public const string Failed = "failed";
}

// Something the person asked SentinelGPT's agent to remember ("we host on DigitalOcean"), for
// every later chat. Their own: listed, added and forgotten on the What SentinelGPT did page.
public sealed class SentinelAgentMemory : AuditableEntity
{
    public required string Fact { get; set; }
    public Guid? ConversationId { get; set; }
}

// Durable copy of a Notion-hosted file. Notion API file URLs are signed and expire, so
// imported page blocks point at this local record instead of retaining the temporary URL.
public sealed class SentinelImportedFile : AuditableEntity
{
    public required string NotionBlockId { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public required byte[] Content { get; set; }
    public long SizeBytes { get; set; }
}

public static class WikiDatabasePropertyTypes
{
    // Exactly one Title property per database (required, primary label) - every other type
    // is repeatable.
    public const string Title = "title";
    public const string Text = "text";
    public const string Number = "number";
    public const string Select = "select";
    public const string MultiSelect = "multiSelect";
    public const string Date = "date";
    public const string Checkbox = "checkbox";
    public const string Url = "url";
    public const string Person = "person";
    public const string Files = "files";
    public const string Place = "place";
    public const string Formula = "formula";
    public const string Relation = "relation";
    public const string Rollup = "rollup";
    // Auto-populated, read-only, backed by the row's own CreatedAt - never stored in
    // PropertyValuesJson.
    public const string CreatedTime = "createdTime";
    // Same "auto-populated, read-only, never stored" shape as CreatedTime, backed by the
    // row's own UpdatedAt/UpdatedBy/CreatedBy instead.
    public const string LastEditedTime = "lastEditedTime";
    public const string LastEditedBy = "lastEditedBy";
    public const string CreatedBy = "createdBy";
    // Text-shaped storage (same as Text/Url), distinguished only for display (mailto:/tel:
    // links) - no separate validation is enforced server-side.
    public const string Email = "email";
    public const string Phone = "phone";
    // Same single-option storage as Select, but each WikiDatabasePropertyOption also carries
    // a Group (see WikiDatabaseStatusGroups) so Board views can group by group instead of by
    // raw option, matching Notion's Status property.
    public const string Status = "status";
    // Never stores a per-row value (like Formula/Rollup, it's excluded from SaveRowAsync's
    // incoming values) - its ConfigJson instead names an Automation workflow to run on click.
    // Wired to actually invoke that workflow in the Automation phase of this build-out.
    public const string Button = "button";
    // Auto-assigned once at row creation (never re-assigned on edit), scoped to the database:
    // stored as a plain Number value, optionally rendered with a prefix - see
    // WikiDatabasePropertyConfiguration.UniqueIdPrefix.
    public const string UniqueId = "uniqueId";
    // User-togglable "Verified"/"Not verified" stamp carrying who verified it and when -
    // see WikiVerificationState.
    public const string Verification = "verification";
    // Text-shaped storage (like Text/Email), but never client-writable - populated only by
    // WikiDatabaseService.GenerateAiFieldValueAsync, triggered explicitly by a "Generate"
    // click on the cell (never automatically on row save - an LLM call is slow and costs
    // real inference time, unlike Formula/Rollup's cheap synchronous re-materialization on
    // every read). ConfigJson carries AiPromptTemplate ("[Property Name]" references,
    // resolved the same way WikiDatabaseComputation's formula engine already resolves
    // bracketed property references) and AiModel (the Ollama model to call).
    public const string AiField = "aiField";
}

public static class WikiDatabaseStatusGroups
{
    public const string ToDo = "todo";
    public const string InProgress = "inProgress";
    public const string Complete = "complete";

    public static IReadOnlyList<string> All { get; } = [ToDo, InProgress, Complete];
}

public static class WikiDatabaseViewTypes
{
    public const string Table = "table";
    public const string Board = "board";
    public const string List = "list";
    public const string Gallery = "gallery";
    public const string Calendar = "calendar";
    public const string Timeline = "timeline";
    public const string Chart = "chart";
    public const string Form = "form";
    public const string Map = "map";
    public const string Feed = "feed";
    public const string Dashboard = "dashboard";
    // F-426 (03-12-26): rows as a mind map (branches by a select property, sub-items beneath).
    public const string MindMap = "mindmap";
    // F-427 / F-428 / F-429 / F-084 (03-12-26): each person's work by day against a daily capacity.
    public const string Workload = "workload";
    // F-433 (03-12-26): a page from a known embed provider (WikiEmbedResolver) shown as a view.
    public const string Embed = "embed";
}

// Slots into the same sidebar tree as WikiPage (ParentWikiPageId). Page blocks may reference
// a database by id, but the canonical schema/rows stay here rather than being duplicated in
// block JSON; see docs/WIKI_NOTION_CLONE.md for the linked-vs-inline database distinction.
public sealed class WikiDatabase : AuditableEntity
{
    public required string Title { get; set; }
    public string? Icon { get; set; }
    public Guid? ParentWikiPageId { get; set; }
    // See WikiPage.WorkspaceId: read only when the database has no parent page.
    public Guid? WorkspaceId { get; set; }
    public int SortOrder { get; set; }
    // See WikiPage.NotionId/NotionArchivedAt - same upsert-by-external-id + soft-archive
    // reconciliation, applied to databases instead of pages.
    public string? NotionId { get; set; }
    public DateTimeOffset? NotionArchivedAt { get; set; }
    public DateTimeOffset? NotionLastEditedAt { get; set; }
    public string? NotionExportId { get; set; }
    // Local, user-initiated soft-delete - see WikiPage.TrashedAt's own comment. Trashing a
    // database does not touch its rows; they're hidden transitively because the database
    // itself is excluded from normal loads, and reappear automatically on restore.
    public DateTimeOffset? TrashedAt { get; set; }
    // A structural lock mirrors Notion's database lock: rows remain editable and can be added,
    // while shared schema, view, metadata, and row-template mutations are rejected server-side.
    public bool IsLocked { get; set; }
    public ICollection<WikiDatabaseProperty> Properties { get; set; } = new List<WikiDatabaseProperty>();
    public ICollection<WikiDatabaseRow> Rows { get; set; } = new List<WikiDatabaseRow>();
    public ICollection<WikiDatabaseView> Views { get; set; } = new List<WikiDatabaseView>();
    public ICollection<WikiDatabaseRowTemplate> RowTemplates { get; set; } = new List<WikiDatabaseRowTemplate>();
    public ICollection<WikiDatabaseRowRecurrence> RowRecurrences { get; set; } = new List<WikiDatabaseRowRecurrence>();
}

public sealed class WikiDatabaseProperty : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public required string Name { get; set; }
    public required string Type { get; set; }
    public int SortOrder { get; set; }
    // Per-type configuration: Select/MultiSelect options, Formula expression, Relation
    // target/reciprocal-property identifiers, or Rollup relation/target/aggregation identifiers.
    public string ConfigJson { get; set; } = "{}";
    // See WikiPage.NotionId - lets NotionSyncService upsert this property by Notion's own
    // property id on re-sync instead of duplicating it.
    public string? NotionId { get; set; }
    public WikiDatabase? WikiDatabase { get; set; }
}

public sealed class WikiDatabaseRow : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public int SortOrder { get; set; }
    // Dictionary<propertyId (string GUID), value> - value shape depends on the property's
    // Type: string for text/url/select, decimal for number, bool for checkbox, string[] of
    // option ids for multiSelect, ISO-8601 string for date. CreatedTime is never stored
    // here - it reads straight from CreatedAt.
    public string PropertyValuesJson { get; set; } = "{}";
    // Like every Notion database item, a Sentinel row is also a page with its own blocks.
    // PropertyValuesJson remains the view/schema data shown in tables and boards; BlocksJson
    // is the document body opened from any database view.
    public string BlocksJson { get; set; } = "[]";
    // Same as WikiPage.Icon/CoverImageUrl - a row is a page too, so it gets the same
    // presentation fields.
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    // See WikiPage.NotionId/NotionArchivedAt.
    public string? NotionId { get; set; }
    public DateTimeOffset? NotionArchivedAt { get; set; }
    public DateTimeOffset? NotionLastEditedAt { get; set; }
    // App-managed optimistic concurrency for the row's BlocksJson body, same idea as
    // WikiPage.ContentVersion - "a row is a page too" (see BlocksJson's own comment above), so it
    // gets the same full-replace-save-with-no-conflict-detection risk WikiPage already solves.
    // Incremented by WikiDatabaseService.SaveRowAsync on every successful body save.
    public long ConcurrencyVersion { get; set; } = 1;
    public string? NotionExportId { get; set; }
    // Local, user-initiated soft-delete - see WikiPage.TrashedAt's own comment. Independent of
    // the parent WikiDatabase's own TrashedAt, for trashing a single row without trashing the
    // whole database.
    public DateTimeOffset? TrashedAt { get; set; }
    // Sub-items: a row nested under another row in the SAME database, distinct from Relation
    // (which links rows across two properties/databases). Null means top-level. The database
    // relationship uses ON DELETE SET NULL so deleting a parent promotes its children to roots.
    public Guid? ParentRowId { get; set; }
    public WikiDatabase? WikiDatabase { get; set; }
    public ICollection<WikiDatabaseRowRevision> Revisions { get; set; } = new List<WikiDatabaseRowRevision>();
}

// Boards' flow metrics (cycle time, card age, cumulative flow): one row per change of a database
// row's Status or Select value, whichever write made it - ApplicationDbContext records them on save.
// From is null for a new row. AtUnixSeconds because SQLite can't range-compare a DateTimeOffset.
public sealed class WikiDatabaseRowStatusChange : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public Guid RowId { get; set; }
    public Guid PropertyId { get; set; }
    public string? FromOptionId { get; set; }
    public string? ToOptionId { get; set; }
    public long AtUnixSeconds { get; set; }
}

// A board's own settings (Boards, .claude/plans/kanban-boards-2026-10.md): WIP limits, swimlanes,
// card age, its look. One row per board database; SettingsJson is KanbanSettings.
public sealed class KanbanBoardSettings : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public string SettingsJson { get; set; } = "{}";
}

// A reusable starting state for new rows in one database. Property IDs remain those of the
// owning database; materialization filters stale/system-managed keys before SaveRowAsync.
public sealed class WikiDatabaseRowTemplate : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public string BlocksJson { get; set; } = "[]";
    public string DefaultPropertyValuesJson { get; set; } = "{}";
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    public WikiDatabase? WikiDatabase { get; set; }
}

// A recurring row is "materialize this template again on a schedule" - it deliberately points
// at a WikiDatabaseRowTemplate rather than a live WikiDatabaseRow, so editing or deleting a row
// created from an earlier firing never disturbs future ones, and CreateRowFromTemplateAsync
// (already the exact operation "New row" from a template performs by hand) is the entire
// materialization step; no separate cloning logic needed.
public sealed class WikiDatabaseRowRecurrence : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public Guid WikiDatabaseRowTemplateId { get; set; }
    public required string CronExpression { get; set; }
    public bool IsActive { get; set; } = true;
    // Dual DateTimeOffset/long fields, same pattern as AutomationWorkflow.NextScheduledAt(UnixSeconds)
    // - SQLite can't translate a DateTimeOffset range comparison or ORDER BY, so the sweep query
    // that finds due recurrences filters on the long column, never the DateTimeOffset one.
    public DateTimeOffset? NextRunAt { get; set; }
    public long? NextRunAtUnixSeconds { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public WikiDatabase? WikiDatabase { get; set; }
    public WikiDatabaseRowTemplate? WikiDatabaseRowTemplate { get; set; }
}

// Bounded DB-snapshot history for a row's page body, mirroring WikiPageRevision exactly
// (same MaxRevisionsPerPage trim-on-save pattern - see WikiDatabaseService). Kept as its
// own table rather than reusing WikiPageRevision: that entity's WikiPageId FK and
// (WikiPageId, RevisionNumber) unique index are non-nullable and single-owner, so sharing
// it would mean relaxing both to support two different parent types.
public sealed class WikiDatabaseRowRevision : AuditableEntity
{
    public Guid WikiDatabaseRowId { get; set; }
    public int RevisionNumber { get; set; }
    public string BlocksJson { get; set; } = "[]";
    public string? Icon { get; set; }
    public string? CoverImageUrl { get; set; }
    public string Label { get; set; } = string.Empty;
    public WikiDatabaseRow? WikiDatabaseRow { get; set; }
}

public sealed class WikiDatabaseView : AuditableEntity
{
    public Guid WikiDatabaseId { get; set; }
    public required string Name { get; set; }
    public required string Type { get; set; }
    public int SortOrder { get; set; }
    // {"filters":[{"propertyId","operator","value"}],"sorts":[{"propertyId","direction"}],
    //  "groupByPropertyId":"..."} (groupByPropertyId is board-only).
    public string ConfigJson { get; set; } = "{}";
    public string? NotionId { get; set; }
    public WikiDatabase? WikiDatabase { get; set; }
}

// Per-user filter/sort override layered on top of a shared WikiDatabaseView, mirroring how
// SentinelNavigationEntry overlays per-user state on a shared target without touching it.
// Only Filters/Sorts/FilterGroup from ConfigJson are read back out at merge time - every other
// view setting (grouping, page property order, etc.) always stays shared.
public sealed class WikiDatabaseViewPersonalization : AuditableEntity
{
    public Guid WikiDatabaseViewId { get; set; }
    public required string Username { get; set; }
    public string ConfigJson { get; set; } = "{}";
}

public static class CmsFontPairings
{
    public const string Elegant = "elegant";
    public const string Modern = "modern";
    public const string Classic = "classic";
}

public static class PublicationWindows
{
    public static bool IsVisible(string status, string publishedStatus, DateTimeOffset? publishedAt, DateTimeOffset now) =>
        string.Equals(status, publishedStatus, StringComparison.Ordinal)
        && publishedAt is { } publishAt
        && publishAt <= now;
}

public sealed class CmsSite : AuditableEntity
{
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public string Theme { get; set; } = "Default";
    public string CustomCss { get; set; } = string.Empty;

    // WordPress-style "theme locations": NavMenuJson is the Primary (header) menu — the
    // original single nav menu field, kept under its original name so existing sites'
    // menus survive untouched — and FooterNavMenuJson is the new Footer location. Two
    // flat, named locations (matching what a typical WordPress default theme registers)
    // rather than a generic n-location system, since that's all this site needs.
    public string NavMenuJson { get; set; } = "[]";
    public string FooterNavMenuJson { get; set; } = "[]";

    // Global design tokens (Elementor-style "Global Colors/Fonts") applied site-wide via
    // PublicSiteHtmlRenderer.Layout — defaults match the hardcoded values public-site.css
    // already shipped with, so existing sites render identically until an admin changes them.
    public string AccentColorHex { get; set; } = "#4f72a8"; // slate blue since 04-12-26 (was amber)
    public string FontPairingKey { get; set; } = CmsFontPairings.Elegant;
    public string LogoUrl { get; set; } = string.Empty;
    public string FaviconUrl { get; set; } = string.Empty;

    // A fuller token set (named colors + a type scale + a spacing scale) than AccentColorHex/
    // FontPairingKey alone provide - see GwsBusinessSuite.Application.CmsBuilder.DesignTokenSet.
    // Additive: a widget's WidgetStyle only resolves against this when it references a token by
    // name, so every existing page with raw hex/size values renders identically either way.
    public string DesignTokensJson { get; set; } = "{}";

    // When set, every "form" widget submission anywhere on this site sends a notification email
    // here (see FormSubmissionService.SubmitAsync) with a link into the admin submission detail
    // page. Empty = no notification (the pre-existing, silent-save-only behavior), so this is
    // opt-in per site rather than forced on.
    public string FormNotificationEmail { get; set; } = string.Empty;
}

public static class CmsPageStatuses
{
    public const string Draft = "Draft";
    public const string Published = "Published";
}

// Site-wide header/footer regions, built in the page editor like any page but never listed,
// routed or indexed as one (ApplicationDbContext gives CmsPage a Region == null query filter).
public static class CmsPageRegions
{
    public const string Header = "header";
    public const string Footer = "footer";

    public static readonly string[] All = [Header, Footer];

    // Reserved slugs - CreateSlug never produces a leading underscore, so no real page can collide.
    public static string SlugFor(string region) => $"_site-{region}";
}

public sealed class CmsPage : AuditableEntity
{
    public Guid SiteId { get; set; }
    // null for a normal page; CmsPageRegions.Header/Footer for the site-wide header/footer.
    public string? Region { get; set; }
    public Guid? ParentPageId { get; set; }
    public Guid? CategoryId { get; set; }
    public required string Title { get; set; }
    public required string Slug { get; set; }
    public string BlocksJson { get; set; } = "[]";
    // The live, publicly-rendered content. On a Published page this is only ever replaced by an
    // explicit "Publish changes" - autosaved edits land in DraftBlocksJson instead, so editing a
    // live page no longer pushes every keystroke to the public site.
    // Null means "no unpublished changes"; non-null means this page has a draft ahead of the live
    // copy. A Draft-status page has nothing public to protect, so its edits go straight to
    // BlocksJson and this stays null.
    public string? DraftBlocksJson { get; set; }
    public string MetaTitle { get; set; } = string.Empty;
    public string MetaDescription { get; set; } = string.Empty;
    public string OgImageUrl { get; set; } = string.Empty;
    public string CanonicalUrl { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public string CustomCss { get; set; } = string.Empty;
    public string Status { get; set; } = CmsPageStatuses.Draft;
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? TrashedAt { get; set; }
    // Part 6.1 (structured content fields) - Dictionary<propertyId(GUID string), value>,
    // same shape/helpers convention as WikiDatabaseRow.PropertyValuesJson/WikiPropertyValues,
    // keyed against this site's CmsPageProperty definitions.
    public string PropertyValuesJson { get; set; } = "{}";
    // Part 6.5 (scheduled publishing) - true only while this page's cms.pagePublishedTrigger
    // fire has been deferred because PublishedAt was in the future at save time (see
    // CmsBuilderService.SavePageAsync); CmsScheduledPublishBackgroundService clears it and fires
    // the trigger once PublishedAt actually arrives, so automations react at the real publish
    // moment instead of the moment someone scheduled it.
    public bool ScheduledPublishTriggerPending { get; set; }
    // App-managed optimistic concurrency, same idea as WikiPage.ContentVersion - a full-replace
    // save with no version check lets two admins editing the same page (Canvas Studio and/or
    // EditPage.razor, in one tab or two) silently overwrite each other with no warning.
    // Incremented by CmsBuilderService.SavePageAsync on every successful update.
    public long ConcurrencyVersion { get; set; } = 1;
    // Client-safe structural locking (Phase 2) - the page-level default a section/widget falls
    // back to when its own EditPermission is "Inherit". One of "Open"/"ContentOnly"/"Locked"
    // (see GwsBusinessSuite.Application.CmsBuilder.CmsEditPermissions - not referenced directly
    // since Domain doesn't depend on Application, same reason CmsPageStatuses below is defined
    // here rather than shared). Defaults to "Open" so existing pages are unaffected.
    public string EditPermission { get; set; } = "Open";
}

// Part 6.1: one row per typed custom field defined for a CmsSite (shared across every page on
// that site, same "define once, use per-row" relationship WikiDatabaseProperty has to
// WikiDatabase) - mirrors WikiDatabaseProperty's own shape exactly, narrowed to the field types
// a CMS page actually needs (see CmsPagePropertyTypes) rather than reusing the full
// Formula/Relation/Rollup/Person/etc. vocabulary built for Sentinel databases.
public sealed class CmsPageProperty : AuditableEntity
{
    public Guid SiteId { get; set; }
    public required string Name { get; set; }
    public required string Type { get; set; }
    public int SortOrder { get; set; }
    // Only Select uses this today (a JSON array of option strings) - present for the same
    // forward-compatible reason WikiDatabaseProperty.ConfigJson exists.
    public string ConfigJson { get; set; } = "{}";
}

public static class CmsPagePropertyTypes
{
    public const string Text = "Text";
    public const string Number = "Number";
    public const string Date = "Date";
    public const string Select = "Select";
    public const string MediaReference = "MediaReference";

    public static readonly string[] All = [Text, Number, Date, Select, MediaReference];
}

public sealed class CmsPageCategory : AuditableEntity
{
    public Guid SiteId { get; set; }
    public required string Name { get; set; }
    public required string Slug { get; set; }
}

public sealed class CmsPageRevision : AuditableEntity
{
    public Guid PageId { get; set; }
    public int RevisionNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string BlocksJson { get; set; } = "[]";
    public string MetaTitle { get; set; } = string.Empty;
    public string MetaDescription { get; set; } = string.Empty;
    public string OgImageUrl { get; set; } = string.Empty;
    public string CanonicalUrl { get; set; } = string.Empty;
    public Guid? CategoryId { get; set; }
    public string Tags { get; set; } = string.Empty;
    public string CustomCss { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public static class GlobalBlockKinds
{
    public const string Widget = "Widget";
    public const string Section = "Section";
}

public sealed class GlobalBlock : AuditableEntity
{
    public Guid SiteId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = GlobalBlockKinds.Widget;
    public string? WidgetType { get; set; }
    public string Json { get; set; } = "{}";
    // Phase 3 (per-instance overrides) - a JSON string array of this block's own Props keys
    // that each placement may diverge on independently instead of staying 100% synced (e.g. a
    // shared "product box" widget where every placement shares layout/style but has its own
    // title/link). Widget-kind blocks only; empty for Section blocks. See
    // GwsBusinessSuite.Application.CmsBuilder.GlobalBlockOverridableFields.
    public string OverridableFieldsJson { get; set; } = "[]";
}

public sealed class MediaAsset : AuditableEntity
{
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public required string DataUri { get; set; }
    public string AltText { get; set; } = string.Empty;
    public long SizeBytes { get; set; }

    // Null means "no thumbnail was generated" - either the original was already small
    // enough that a separate copy wouldn't help, or generation failed - and callers fall
    // back to serving DataUri directly (see MediaLibraryService.GetThumbnailContentAsync).
    // Always image/jpeg regardless of the original's format, to keep this small.
    public string? ThumbnailDataUri { get; set; }

    // Media on disk (MediaLibraryService + IMediaFileStore). StoragePath is the original's path
    // inside the media folder; null until the file is written. The database copies (DataUri,
    // ThumbnailDataUri) are kept for a grace period after StoredAt so a rolled-back release, which
    // only reads the database, still has every image; they're cleared once that's passed.
    public string? StoragePath { get; set; }
    public DateTimeOffset? StoredAt { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    // DAM organization & non-destructive focal point (18-12-26).
    public string Folder { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public double FocalPointX { get; set; } = 0.5;
    public double FocalPointY { get; set; } = 0.5;
}

public sealed class FormSubmission : AuditableEntity
{
    public Guid PageId { get; set; }

    // JSON object of { fieldLabel: submittedValue }, since the "form" widget lets an admin
    // define arbitrary fields per page — there's no fixed set of columns that covers every
    // form. Keyed by the field's configured display Label (resolved from the page's live
    // widget config at submit time - see Program.cs's ResolveFormFieldMetadata), falling back
    // to the raw posted field key for any field the resolver can't find (e.g. the page's
    // form widget was edited/removed after this submission arrived).
    public string FieldsJson { get; set; } = "{}";

    public bool IsRead { get; set; }

    // Structured identity fields, resolved at submit time from whichever form fields the page
    // builder admin marked with a role (email/name/company/phone) - see the "form" widget's
    // FormFieldDef.Role. Null when the widget has no field mapped to that role, or for
    // submissions that predate this feature. Separate from FieldsJson (the full raw record,
    // unchanged) so other features (CRM auto-link, the manual "Create Contact" button) can read
    // a reliable value instead of guessing at admin-chosen JSON labels.
    public string? Email { get; set; }
    public string? FullName { get; set; }
    public string? Company { get; set; }
    public string? Phone { get; set; }

    // Loosely linked (no FK) once a Contact has been created/matched for this submission -
    // either automatically (the widget's "Create CRM contacts" opt-in) or manually (the
    // FormSubmissionDetail "Create Contact" button). Same loose-reference convention as
    // Booking.ContactId/ClientPortalLoginToken.ContactId.
    public Guid? ContactId { get; set; }
}

public static class CommentStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Spam = "Spam";
}

public sealed class Comment : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public Guid? ParentCommentId { get; set; }
    public string AuthorName { get; set; } = string.Empty;

    // Collected for the admin's own reference (spam-pattern review, potential future
    // notification/Gravatar) but never rendered on the public site.
    public string AuthorEmail { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;
    public string Status { get; set; } = CommentStatuses.Pending;
}

public static class DockerHealthAlertSeverity
{
    public const string Warning = "Warning";
    public const string Error = "Error";
}

public sealed class DockerHealthAlert : AuditableEntity
{
    public string ContainerName { get; set; } = string.Empty;
    public string Severity { get; set; } = DockerHealthAlertSeverity.Error;

    // e.g. "Exited with code 137 (out of memory)" - the human-readable summary shown
    // in the notification bell and the alert history on the container's detail page.
    public string Message { get; set; } = string.Empty;

    public bool IsRead { get; set; }
}

public sealed class DockerActionLog : AuditableEntity
{
    // "droplet" for DigitalOcean-level actions (Reboot/Resize/Snapshot) that
    // aren't scoped to a single container.
    public string ContainerName { get; set; } = string.Empty;

    // Start/Stop/Restart/Remove/Pull/Recreate/Exec/Reboot/Resize/Snapshot/SshConnect/SshDisconnect
    public string Action { get; set; } = string.Empty;

    // Set only for Exec.
    public string? Command { get; set; }

    public bool Succeeded { get; set; }

    // Truncated output on success, error message on failure.
    public string? ResultSummary { get; set; }

    public string PerformedBy { get; set; } = string.Empty;
}

public sealed class DigitalOceanSettings : AuditableEntity
{
    // Singleton row — always upserted using WellKnownId.
    public static readonly Guid WellKnownId = new("d0000000-0000-0000-0000-000000000001");

    public string ApiToken { get; set; } = string.Empty;

    // Optional manual override; auto-detected from the droplet's local metadata
    // service (169.254.169.254) when blank and reachable.
    public string DropletId { get; set; } = string.Empty;

    // SSH terminal connection (private-key auth only). SshPrivateKey and
    // SshPrivateKeyPassphrase are protected via ISecretProtector, same as ApiToken.
    public string SshUsername { get; set; } = "root";
    public int SshPort { get; set; } = 22;
    public string SshPrivateKey { get; set; } = string.Empty;
    public string? SshPrivateKeyPassphrase { get; set; }

    // SHA256 fingerprint of the host key pinned on first successful connect. Not a
    // secret, so it's stored in plain text - encrypting it would make the "did the
    // host key change" check depend on decryption succeeding, when it should instead
    // fail safe (unreadable must never be treated as "no pinned key, allow anything").
    public string? SshHostKeyFingerprint { get; set; }
}

public sealed class CjConnectorSettings : AuditableEntity
{
    // Singleton row — always upserted using WellKnownId.
    public static readonly Guid WellKnownId = new("c0c00000-0000-0000-0000-000000000001");

    public string DeveloperKey { get; set; } = string.Empty;
    public string PublisherId { get; set; } = string.Empty;
    public string WebsiteId { get; set; } = string.Empty;
    public string EndpointUrl { get; set; } = "https://commissions.api.cj.com/query";
    public int MaxResults { get; set; } = 100;
    public bool AutomaticArticleRotationEnabled { get; set; } = true;
}

// WordPress-style "Settings" (General/Reading/Writing/Media/AI) — a singleton row for
// site-wide configuration that previously had no admin UI at all (see CmsSite for the
// site's Name/Slug/branding, which this deliberately does not duplicate).
public sealed class SiteSettings : AuditableEntity
{
    public static readonly Guid WellKnownId = new("51771145-0000-0000-0000-000000000001");

    public int PostsPerPage { get; set; } = 12;
    public Guid? DefaultArticleCategoryId { get; set; }
    public string? DefaultAuthorByline { get; set; }
    // Comma-separated AdminFeatures keys hidden from the admin navigation. Hiding, not
    // disabling: the routes still work, so a bookmark keeps functioning and re-enabling is a
    // checkbox rather than a deploy. Exists because 57 admin pages make the dozen actually in
    // use harder to find - several features have never held a single row in production.
    public string? HiddenNavKeys { get; set; }
    public string? OllamaModelOverride { get; set; }
    public int? OllamaTimeoutMinutesOverride { get; set; }
    public string? HeroImageModelOverride { get; set; }
    public int MaxMediaUploadSizeMb { get; set; } = 8;
    // Feeds Overwatch's camera ANALYZE button. No safe app-wide default exists (the main
    // sentinelgpt chat model is text-only) - unset means "feature unavailable," matching
    // HeroImageModelOverride's own no-fallback shape.
    public string? VisionModelOverride { get; set; }
    public int AnalyticsRetentionDays { get; set; } = 365;
}

public sealed class AffiliateOffer : AuditableEntity
{
    public required string Network { get; set; }
    public required string AdvertiserId { get; set; }
    public required string AdvertiserName { get; set; }
    public required string LinkName { get; set; }
    public string? RelationshipStatus { get; set; }
    public string? Category { get; set; }
    public string? TrackingUrl { get; set; }
    public string? ImageUrl { get; set; }
    public DateTimeOffset? PromotionEndsAt { get; set; }
}

public sealed class SeoArticleDraft : AuditableEntity
{
    public Guid? SeriesId { get; set; }
    public int? SeriesOrder { get; set; }
    public required string Topic { get; set; }
    public required string TargetAudience { get; set; }
    public string PrimaryKeyword { get; set; } = string.Empty;
    public string SecondaryKeywords { get; set; } = string.Empty;
    public string Status { get; set; } = SeoArticleDraftStatuses.Draft;
    public string Title { get; set; } = string.Empty;
    public string MetaDescription { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string EstimatedReadingTime { get; set; } = string.Empty;
    public Guid? CategoryId { get; set; }
    // Comma-separated free-form tags (same convention as SecondaryKeywords / WatchedTopic.Keywords).
    public string Tags { get; set; } = string.Empty;
    public string OutlineMarkdown { get; set; } = string.Empty;
    public string ArticleMarkdown { get; set; } = string.Empty;
    public string SeoChecklistMarkdown { get; set; } = string.Empty;
    public string SourceNotesMarkdown { get; set; } = string.Empty;
    public string RequestedModifications { get; set; } = string.Empty;
    public string HeroImagePrompt { get; set; } = string.Empty;
    public string HeroImageAltText { get; set; } = string.Empty;
    public string HeroImageDataUri { get; set; } = string.Empty;
    public string HeroImageThemeLabel { get; set; } = string.Empty;
    public string HeroImageAccentLabel { get; set; } = string.Empty;
    public string HeroImageCaption { get; set; } = string.Empty;
    public string HeroImageProvider { get; set; } = string.Empty;
    public string HeroImageConfiguredModel { get; set; } = string.Empty;
    public string HeroImageAvailableModelsSummary { get; set; } = string.Empty;
    public string HeroImageStatusMessage { get; set; } = string.Empty;
    public bool IsHeroImageGeneratedByOllama { get; set; }
    public int RevisionNumber { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public DateTimeOffset? ScheduledPublishAt { get; set; }
    public string ResearchContextJson { get; set; } = string.Empty;
    public string VerificationReportJson { get; set; } = string.Empty;
    public string VisualAssetsJson { get; set; } = string.Empty;
    public bool IncludeSourceBasisOnPublish { get; set; } = true;
    public string WriterModelUsed { get; set; } = string.Empty;
    public bool InitialRoslynPassed { get; set; }
    public string InitialMarkdownSnapshot { get; set; } = string.Empty;
    public ICollection<SeoArticleAffiliatePlacement> AffiliatePlacements { get; set; } = new List<SeoArticleAffiliatePlacement>();
    public ICollection<SeoArticleWorkflowEvent> WorkflowEvents { get; set; } = new List<SeoArticleWorkflowEvent>();
    public ICollection<SeoArticleDraftRevision> Revisions { get; set; } = new List<SeoArticleDraftRevision>();
    public SeoArticleSeries? Series { get; set; }
}

public sealed class SeoArticleSeries : AuditableEntity
{
    public required string Title { get; set; }
    public required string Premise { get; set; }
    public string SeriesBibleJson { get; set; } = string.Empty;
    public int DefaultCadenceDays { get; set; } = 3;
    public ICollection<SeoArticleDraft> Drafts { get; set; } = new List<SeoArticleDraft>();
}

public static class ContentStudioJobKinds
{
    public const string Single = "Single";
    public const string Series = "Series";
}

public static class ContentStudioJobStatuses
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Paused = "Paused";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
}

public sealed class ContentStudioJob : AuditableEntity
{
    public string Kind { get; set; } = ContentStudioJobKinds.Series;
    public string Status { get; set; } = ContentStudioJobStatuses.Queued;
    public string Title { get; set; } = string.Empty;
    public Guid? SeriesId { get; set; }
    public Guid? DraftId { get; set; }
    public string PlanJson { get; set; } = string.Empty;
    public int CompletedSteps { get; set; }
    public int TotalSteps { get; set; }
    public string CurrentStage { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public DateTimeOffset? CompletedAt { get; set; }
}

public static class ContentStudioMemoryKinds
{
    public const string Rule = "Rule";
    public const string GoldenExemplar = "GoldenExemplar";
}

public static class ContentStudioOutcomeStatuses
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Published = "Published";
    public const string Rejected = "Rejected";
}

/// <summary>
/// Closed-loop generation outcome telemetry per model so AI Studio routes future articles to the
/// statistically highest-performing Mac model (Roslyn compile rate, SEO score, low edit distance,
/// and approval rate) rather than relying solely on static defaults.
/// </summary>
public sealed class ContentStudioModelOutcome : AuditableEntity
{
    public Guid DraftId { get; set; }
    public string ModelName { get; set; } = string.Empty;
    public string CoderModelName { get; set; } = string.Empty;
    public string TopicCategory { get; set; } = "Reference";
    public bool FirstPassRoslynClean { get; set; }
    public int RoslynErrorCount { get; set; }
    public int SeoScore { get; set; }
    public double ClaimPassRate { get; set; } = 1.0;
    public double EditDistanceRatio { get; set; }
    public int RevisionCount { get; set; }
    public string OutcomeStatus { get; set; } = ContentStudioOutcomeStatuses.Pending;
}

/// <summary>
/// Teacher-to-student editorial knowledge distilled from high-performing teacher models (e.g.
/// qwen3.6) and Grant's own revisions/edits. Injected dynamically into SentinelGPT and other
/// models on future drafts so writing quality climbs over time without risking weight drift.
/// </summary>
public sealed class ContentStudioEditorialMemory : AuditableEntity
{
    public string Kind { get; set; } = ContentStudioMemoryKinds.Rule;
    public string Title { get; set; } = string.Empty;
    public string TopicTags { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string SourceModel { get; set; } = string.Empty;
    public Guid? SourceDraftId { get; set; }
    public int QualityScore { get; set; } = 85;
    public bool IsPinned { get; set; }
    public bool IsActive { get; set; } = true;
    public int TimesApplied { get; set; }
}

public sealed class SeoArticleDraftRevision : AuditableEntity
{
    public Guid SeoArticleDraftId { get; set; }
    public int VersionNumber { get; set; }
    public string ArticleMarkdown { get; set; } = string.Empty;
    public string OutlineMarkdown { get; set; } = string.Empty;
    public string ChangeType { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public SeoArticleDraft? Draft { get; set; }
}

public sealed class SeoArticleAffiliatePlacement : AuditableEntity
{
    public Guid SeoArticleDraftId { get; set; }
    public string SlotToken { get; set; } = string.Empty;
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string LinkName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string TrackingUrl { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string CallToActionText { get; set; } = "Explore Offer";
    public int SortOrder { get; set; }
    public SeoArticleDraft? Draft { get; set; }
}

public sealed class SeoArticleAffiliateInteraction : AuditableEntity
{
    public Guid SeoArticleDraftId { get; set; }
    public string SlotToken { get; set; } = string.Empty;
    public string AdvertiserId { get; set; } = string.Empty;
    public string EventType { get; set; } = AffiliateInteractionEventTypes.Impression;
}

public sealed class SeoArticleWorkflowEvent : AuditableEntity
{
    public Guid SeoArticleDraftId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public SeoArticleDraft? Draft { get; set; }
}

public sealed class Article : AuditableEntity
{
    public required string Slug { get; set; }
    public required string Title { get; set; }
    public string? Topic { get; set; }
    public string BodyMarkdown { get; set; } = string.Empty;
    public string MetaDescription { get; set; } = string.Empty;
    public string PrimaryKeyword { get; set; } = string.Empty;
    public string SecondaryKeywords { get; set; } = string.Empty;
    public string Author { get; set; } = "Grant Watson";
    public string EstimatedReadingTime { get; set; } = string.Empty;
    public Guid? CategoryId { get; set; }
    // Comma-separated free-form tags (same convention as SecondaryKeywords / WatchedTopic.Keywords).
    public string Tags { get; set; } = string.Empty;
    public string? HeroImageUrl { get; set; }
    public string HeroImageAltText { get; set; } = string.Empty;
    public string HeroImageCaption { get; set; } = string.Empty;
    public string HeroImageDataUri { get; set; } = string.Empty;
    public string Status { get; set; } = ArticleStatuses.Draft;
    public string Source { get; set; } = ArticleSource.Manual;
    public DateTimeOffset? PublishedAt { get; set; }
    public long? PublishedAtUnixSeconds { get; set; }
    public bool ScheduledPublishTriggerPending { get; set; }
    public Guid? SourceDraftId { get; set; }
    public DateTimeOffset? TrashedAt { get; set; }
    public ICollection<ArticleAffiliatePlacement> AffiliatePlacements { get; set; } = new List<ArticleAffiliatePlacement>();
}

// Version history snapshots for manual & AI-edited articles (18-12-26).
public sealed class ArticleRevision : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public int RevisionNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string MetaDescription { get; set; } = string.Empty;
    public string BodyMarkdown { get; set; } = string.Empty;
    public string SavedBy { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}

// Flat blog taxonomy (no hierarchy) - distinct from ArticleAffiliatePlacement.Category,
// which is an unrelated free-text CJ affiliate-network category string.
public sealed class ArticleCategory : AuditableEntity
{
    public required string Name { get; set; }
    public required string Slug { get; set; }
}

public sealed class ArticleAffiliatePlacement : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public string SlotToken { get; set; } = string.Empty;
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string LinkName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string TrackingUrl { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string CallToActionText { get; set; } = "Explore Offer";
    public int SortOrder { get; set; }
    public Article? Article { get; set; }
}

// One durable CJ assignment for an article's automatic sponsored card. Rows are kept as
// history so a reader who leaves an article open across a rotation boundary still follows
// the offer that was actually displayed. Current assignments are selected by their numeric
// UTC window columns; this keeps the hot public-blog query inside SQLite.
public sealed class ArticleAffiliateRotation : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public Guid AffiliateOfferId { get; set; }
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string LinkName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string TrackingUrl { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string CallToActionText { get; set; } = "Explore Offer";
    public DateTimeOffset StartsAt { get; set; }
    public long StartsAtUnixSeconds { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public long ExpiresAtUnixSeconds { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public long? EndedAtUnixSeconds { get; set; }
    public Article? Article { get; set; }
}

// A real reader clicking a live article's ad card, recorded by the /go/{placementId}
// redirect endpoint before forwarding to TrackingUrl. Deliberately not FK'd to
// ArticleAffiliatePlacement (only to Article) so click history survives the article
// being re-edited/re-suggested and its placements replaced.
public sealed class ArticleAffiliateClick : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public Guid PlacementId { get; set; }
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string TrackingUrl { get; set; } = string.Empty;

    // SQLite/EF Core can't translate a DateTimeOffset range filter or ORDER BY server-side
    // (see AffiliateAnalyticsService's own comment on this) - this shadow column exists
    // specifically so the analytics dashboard's click query can bound itself with a real,
    // SQL-pushed-down Where+OrderByDescending+Take instead of loading every click row this
    // site has ever recorded into memory.
    public long CreatedAtUnixSeconds { get; set; }

    // Null means this row predates bot filtering and was never classified - it counts as a
    // real click for continuity with historical totals rather than being silently reinterpreted.
    // True/false are real classifications made at record time by AffiliateClickFilter.
    public bool? PassedBotFilter { get; set; }
    public string? FilterReason { get; set; }
}

public static class WebAnalyticsEventNames
{
    public const string PageView = "pageview";
    public const string Engagement = "engagement";
    public const string Purchase = "purchase";
}

// Privacy-first, first-party website telemetry. VisitorKey is a random browser-generated
// identifier capped client-side at 90 days; SessionKey is scoped to the browser session.
// No cookie, fingerprint, raw IP address, full referrer URL, or full user-agent is persisted.
public sealed class WebAnalyticsEvent : AuditableEntity
{
    public required string EventName { get; set; }
    public required string VisitorKey { get; set; }
    public required string SessionKey { get; set; }
    public required string Path { get; set; }
    public string PageTitle { get; set; } = string.Empty;
    public string ReferrerHost { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Medium { get; set; } = string.Empty;
    public string Campaign { get; set; } = string.Empty;
    public string DeviceType { get; set; } = "Unknown";
    public string BrowserFamily { get; set; } = "Unknown";
    public string CountryCode { get; set; } = string.Empty;
    public string CountryName { get; set; } = string.Empty;
    public string RegionCode { get; set; } = string.Empty;
    public string RegionName { get; set; } = string.Empty;
    public int EngagementSeconds { get; set; }
    public long OccurredAtUnixSeconds { get; set; }
    public decimal? RevenueAmount { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string ConversionId { get; set; } = string.Empty;
}

// A deliberately constrained, per-user BI tile. QueryShape, Metric, and Dimension are
// validated against the application-owned catalogue before execution; they are never SQL or
// arbitrary property names. This keeps self-serve reporting away from the live database query
// surface while still letting each staff user compose their own dashboard.
public sealed class BusinessIntelligenceWidget : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Title { get; set; }
    public required string QueryShape { get; set; }
    public required string Metric { get; set; }
    public required string Dimension { get; set; }
    public string Visualization { get; set; } = "Bar";
    public int RangeDays { get; set; } = 30;
    public int SortOrder { get; set; }
    // Spans both dashboard columns instead of one.
    public bool IsWide { get; set; }
    // Optional goal on the chart's total: a floor to reach (default) or, when GoalIsCeiling, a
    // limit to stay under (e.g. SLA breaches). GoalLastMet is the last evaluated state, so the
    // "goal crossed" automation trigger fires once per crossing rather than on every check.
    public decimal? GoalValue { get; set; }
    public bool GoalIsCeiling { get; set; }
    public bool? GoalLastMet { get; set; }
}

// One admin's scheduled BI Dashboards report email: a summary of their own pinned charts.
public sealed class BiReportSubscription : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public bool Enabled { get; set; }
    public string? Recipient { get; set; }
    // 0 = Sunday ... 6 = Saturday, and the hour (0-23) in the server's local time.
    public int DayOfWeek { get; set; } = 1;
    public int HourLocal { get; set; } = 8;
    public DateTimeOffset? LastSentAt { get; set; }
}

// A saved mind-map document: one JSON-serialized node tree per row (Application-layer
// MindMapTreeJson owns the format - this entity stays a dumb "{}" default since Domain can't
// reference Application for a real fresh-root helper), the same "single blob for a tree within
// one document" shape WikiPage.BlocksJson uses, not a ParentId adjacency list - a mind map's
// nodes belong to one document, not to each other across separate rows. MindMapService.CreateAsync
// always overwrites TreeJson with a real fresh-root tree immediately, the same way
// BusinessIntelligenceService.SaveWidgetAsync never relies on entity-level defaults either.
// OwnerUsername is a real filter key (see MindMapService), not just an audit field - every
// list/get/save/delete call is scoped by it.
public sealed class MindMap : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Title { get; set; }
    public string TreeJson { get; set; } = "{}";
    public int SortOrder { get; set; }
    // 28-11-26: mind maps became Sentinel pages (a `mindmap` block). The page this map was copied to,
    // so the copy runs once and the old /admin/mind-maps/{id} address opens it. The row is kept.
    public Guid? MigratedToWikiPageId { get; set; }
}

public static class AnalyticsGoalMatchTypes
{
    public const string Event = "Event";
    public const string PagePath = "PagePath";
    public static readonly string[] All = [Event, PagePath];
}

// A named conversion definition evaluated against the same minimized first-party event
// stream as the dashboard. PagePath patterns are exact unless they end in '*', which
// intentionally means prefix match (for example /checkout/success/*).
public sealed class AnalyticsGoal : AuditableEntity
{
    public required string Name { get; set; }
    public string MatchType { get; set; } = AnalyticsGoalMatchTypes.Event;
    public required string MatchValue { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class AnalyticsFunnel : AuditableEntity
{
    public required string Name { get; set; }
    public bool IsActive { get; set; } = true;
    public ICollection<AnalyticsFunnelStep> Steps { get; set; } = new List<AnalyticsFunnelStep>();
}

public sealed class AnalyticsFunnelStep : AuditableEntity
{
    public Guid AnalyticsFunnelId { get; set; }
    public required string Name { get; set; }
    public string MatchType { get; set; } = AnalyticsGoalMatchTypes.PagePath;
    public required string MatchValue { get; set; }
    public int SortOrder { get; set; }
    public AnalyticsFunnel? AnalyticsFunnel { get; set; }
}

public static class AnalyticsSegmentDimensions
{
    public const string PagePath = "PagePath";
    public const string Event = "Event";
    public const string Source = "Source";
    public const string Medium = "Medium";
    public const string Campaign = "Campaign";
    public const string Referrer = "Referrer";
    public const string Device = "Device";
    public const string Browser = "Browser";
    public static readonly string[] All = [PagePath, Event, Source, Medium, Campaign, Referrer, Device, Browser];
}

public static class AnalyticsSegmentOperators
{
    public const string Is = "Equals";
    public const string Contains = "Contains";
    public const string StartsWith = "StartsWith";
    public static readonly string[] All = [Is, Contains, StartsWith];
}

public sealed class AnalyticsSegment : AuditableEntity
{
    public required string Name { get; set; }
    public ICollection<AnalyticsSegmentRule> Rules { get; set; } = new List<AnalyticsSegmentRule>();
}

public sealed class AnalyticsSegmentRule : AuditableEntity
{
    public Guid AnalyticsSegmentId { get; set; }
    public required string Dimension { get; set; }
    public required string Operator { get; set; }
    public required string Value { get; set; }
    public int SortOrder { get; set; }
    public AnalyticsSegment? AnalyticsSegment { get; set; }
}

// A dated business-context note overlaid on the analytics trend. The date is normalized to
// UTC midnight so SQLite can filter and index report windows without provider-specific date
// conversions. Multiple annotations may intentionally describe different events on one day.
public sealed class AnalyticsAnnotation : AuditableEntity
{
    public long OccurredOnUnixSeconds { get; set; }
    public required string Note { get; set; }
}

public static class AnalyticsReportFrequencies
{
    public const string Weekly = "Weekly";
    public const string Monthly = "Monthly";

    public static readonly string[] All = [Weekly, Monthly];
}

public static class AnalyticsReportDeliveryStatuses
{
    public const string Never = "Never";
    public const string Delivered = "Delivered";
    public const string Failed = "Failed";
}

// Durable delivery policy for one analytics email recipient. The indexed Unix timestamp
// keeps background due-work queries provider-safe on SQLite; delivery timestamps remain
// DateTimeOffset values because they are displayed but never used by a SQL ordering filter.
public sealed class AnalyticsReportSchedule : AuditableEntity
{
    public required string Name { get; set; }
    public required string RecipientEmail { get; set; }
    public string Frequency { get; set; } = AnalyticsReportFrequencies.Weekly;
    public int RangeDays { get; set; } = 7;
    public int DeliveryDay { get; set; } = 1;
    public int DeliveryHourUtc { get; set; } = 13;
    public bool IsActive { get; set; } = true;
    public long? NextRunAtUnixSeconds { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastDeliveredAt { get; set; }
    public string LastStatus { get; set; } = AnalyticsReportDeliveryStatuses.Never;
    public string LastError { get; set; } = string.Empty;
}

public static class SocialNetworks
{
    public const string Facebook = "Facebook";
    public const string X = "X";
    public const string LinkedIn = "LinkedIn";
    public static readonly string[] All = [Facebook, X, LinkedIn];
}

public static class SocialPostStatuses
{
    public const string Draft = "Draft";
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    public const string Scheduled = "Scheduled";
    public const string Publishing = "Publishing";
    public const string Published = "Published";
    public const string PartiallyPublished = "PartiallyPublished";
    public const string Failed = "Failed";

    // A target-level status: this attempt failed but hasn't exhausted its retries yet, so the
    // owning post's overall Status stays Scheduled and the scheduler will pick it up again once
    // NextRetryAt elapses. Only after retries are exhausted does a target become permanently
    // Failed. There is no equivalent post-level status - a post with any RetryPending target
    // reports as Scheduled.
    public const string RetryPending = "RetryPending";
}

// One encrypted server-side credential per social identity/page. ExternalAccountId is a
// Facebook Page id, LinkedIn author URN, or X user id. ProtectedAccessToken is never
// returned to a Razor component.
public sealed class SocialAccount : AuditableEntity
{
    public required string Network { get; set; }
    public required string DisplayName { get; set; }
    public required string ExternalAccountId { get; set; }
    public string ProtectedAccessToken { get; set; } = string.Empty;
    public string ProtectedRefreshToken { get; set; } = string.Empty;
    public DateTimeOffset? TokenExpiresAt { get; set; }
    public string AuthMode { get; set; } = "ManualToken";
    public string OAuthScopes { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset? LastPublishedAt { get; set; }
}

public sealed class SocialPost : AuditableEntity
{
    public required string Title { get; set; }
    public string SourceUrl { get; set; } = string.Empty;
    public string MediaUrl { get; set; } = string.Empty;
    public string MediaAltText { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string Status { get; set; } = SocialPostStatuses.Draft;
    public string ApprovalRequestedBy { get; set; } = string.Empty;
    public string ApprovedBy { get; set; } = string.Empty;
    public DateTimeOffset? ApprovedAt { get; set; }
    public string ApprovalNotes { get; set; } = string.Empty;
    public string UtmSource { get; set; } = string.Empty;
    public string UtmMedium { get; set; } = string.Empty;
    public string UtmCampaign { get; set; } = string.Empty;
    public DateTimeOffset? ScheduledFor { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public ICollection<SocialPostTarget> Targets { get; set; } = new List<SocialPostTarget>();
}

public sealed class SocialPostTarget : AuditableEntity
{
    public Guid SocialPostId { get; set; }
    public Guid SocialAccountId { get; set; }
    public required string Network { get; set; }
    public required string Content { get; set; }
    public string Status { get; set; } = SocialPostStatuses.Draft;
    public string ExternalPostId { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public int RetryCount { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public int LikesCount { get; set; }
    public int CommentsCount { get; set; }
    public int SharesCount { get; set; }
    public int ImpressionsCount { get; set; }
    public int ClicksCount { get; set; }
    public DateTimeOffset? EngagementSyncedAt { get; set; }
    public SocialPost? SocialPost { get; set; }
    public SocialAccount? SocialAccount { get; set; }
}

public static class SocialPostAlertSeverity
{
    public const string Warning = "Warning";
    public const string Error = "Error";
}

// Mirrors DockerHealthAlert's shape/read-tracking so NotificationBell can show both alert
// kinds through the same list/unread-count/mark-read surface. A dedicated table (rather than
// reusing DockerHealthAlert) because ContainerName isn't a meaningful field for a social post.
public sealed class SocialPostAlert : AuditableEntity
{
    public Guid SocialPostId { get; set; }
    public string PostTitle { get; set; } = string.Empty;
    public string Severity { get; set; } = SocialPostAlertSeverity.Error;
    public string Message { get; set; } = string.Empty;
    public bool IsRead { get; set; }
}

// Best-effort import of CJ's own commission/transaction ledger for revenue reporting -
// see CjAffiliateService.FetchCommissionsAsync for the caveat that CJ's GraphQL
// commission-amount fields aren't independently verified against live docs here, so
// parsing is defensive and a schema mismatch just yields no rows rather than a crash.
public sealed class CjCommissionRecord : AuditableEntity
{
    // CJ's own commission/action id, used as the natural key for idempotent re-sync.
    public required string ExternalId { get; set; }
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string ActionStatus { get; set; } = string.Empty;
    public decimal SaleAmount { get; set; }
    public decimal CommissionAmount { get; set; }
    public string Currency { get; set; } = "USD";
    public DateTimeOffset? EventDate { get; set; }
    public DateTimeOffset? PostingDate { get; set; }

    // See ArticleAffiliateClick.CreatedAtUnixSeconds - same shadow-column reason, so the
    // analytics dashboard's commission query can bound itself at the SQL level too.
    public long CreatedAtUnixSeconds { get; set; }
}

public static class ArticleAffiliateSuggestionStatuses
{
    public const string Pending = "Pending";
    public const string Applied = "Applied";
    public const string Dismissed = "Dismissed";
}

// An AI-proposed (Ollama) pairing of an article with an AffiliateOffer, awaiting a one-click
// human Apply/Dismiss before it ever becomes a live ArticleAffiliatePlacement - see
// IAffiliateSuggestionService. Offer fields are snapshotted at generation time (not just an
// AffiliateOfferId FK) so a suggestion still displays sensibly even if the source offer is
// later resynced/removed from CJ.
public sealed class ArticleAffiliateSuggestion : AuditableEntity
{
    public Guid ArticleId { get; set; }
    public Guid AffiliateOfferId { get; set; }
    public string AdvertiserId { get; set; } = string.Empty;
    public string AdvertiserName { get; set; } = string.Empty;
    public string LinkName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string TrackingUrl { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string Reasoning { get; set; } = string.Empty;
    public int Rank { get; set; }
    public string Status { get; set; } = ArticleAffiliateSuggestionStatuses.Pending;
    public Article? Article { get; set; }
}

public static class WatchedTopicTypes
{
    // General: Google News RSS keyword search + dev.to - broad current-events coverage.
    // Technical: Hacker News Algolia search + dev.to, no Google News - keyword news search
    // is mostly noise for narrow programming terms (e.g. "Blazor", "C#"), so technical
    // topics get sources that actually carry developer discussion instead.
    public const string General = "General";
    public const string Technical = "Technical";
    // Feeds: only the topic's own trusted feeds, no search (the release radar, 20-11-26).
    public const string Feeds = "Feeds";

    public static readonly string[] All = [General, Technical, Feeds];
}

public sealed class WatchedTopic : AuditableEntity
{
    public required string Name { get; set; }
    // Comma-separated search terms matched against article title + description
    public string Keywords { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#6366f1";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? LastFetchedAt { get; set; }
    public string TopicType { get; set; } = WatchedTopicTypes.Technical;
    // Newline-separated RSS feed URLs, fetched in full (unfiltered by Keywords) alongside the
    // keyword search - lets a user pin specific trusted outlets rather than relying solely on
    // whatever Google News' aggregator surfaces for a keyword.
    public string TrustedFeedUrls { get; set; } = string.Empty;
    // Why the last refresh of this topic fell short (a feed failed, or the AI takes timed out),
    // shown on the page instead of failing silently. Null when the last refresh was clean.
    public string? LastRefreshIssue { get; set; }
    // Also watch Bluesky's open firehose for these keywords (11-12-26, intelligence unit 19).
    public bool WatchBluesky { get; set; }
}

public sealed class NewsItem : AuditableEntity
{
    // Null = "All News"/"Breaking News" (the shared topicless pool, not tied to a specific topic)
    public Guid? TopicId { get; set; }
    public required string Title { get; set; }
    public required string Url { get; set; }
    public string Source { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; set; }
    // Numeric UTC companions keep range filters and ordering inside SQLite. The original
    // DateTimeOffset values remain the display/source-of-truth fields.
    public long? PublishedAtUnixSeconds { get; set; }
    public string Description { get; set; } = string.Empty;
    public string OllamaSummary { get; set; } = string.Empty;

    // Only ever populated for sources that reliably provide one (e.g. dev.to's
    // cover_image) - Google News RSS items essentially never carry an image.
    public string? ImageUrl { get; set; }

    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
    public long FetchedAtUnixSeconds { get; set; }

    // Community signal (20-11-26): Hacker News points or Lobsters score, when the story is there.
    public int? CommunityScore { get; set; }
    // About how long the article takes to read, from its own text (230 words a minute).
    public int? ReadingMinutes { get; set; }
    // The writer the feed names, for "authors you follow" (20-11-26).
    public string? Author { get; set; }
}

// One event in or around Perry, Warner Robins, Kathleen and Macon (28-11-26), kept so the Civic Watch
// Events desk can show any date or range, and a source's bad hour doesn't empty the list. One row per
// Source and SourceKey (the title and start, since some feeds regenerate their ids on every read).
public sealed class LocalEvent : AuditableEntity
{
    public required string Source { get; set; }
    public required string SourceKey { get; set; }
    public required string Title { get; set; }
    public string Url { get; set; } = string.Empty;
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset? EndAt { get; set; }
    // Numeric UTC companions for range filters inside SQLite (EndAtUnixSeconds is the start when the
    // event has no end), set on save by ApplicationDbContext.
    public long StartAtUnixSeconds { get; set; }
    public long EndAtUnixSeconds { get; set; }
    public bool AllDay { get; set; }
    public string Location { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // LocalEventKinds key: music, arts, sports, meetings...
    public string Kind { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    // The last refresh that saw it; a source's future events it no longer lists are removed.
    public DateTimeOffset LastSeenAt { get; set; }
}

// One of a person's own SentinelGPT commands (29-11-26): typing "/Name" runs Instructions, with the
// tool areas listed in Areas (comma-separated) offered. Private to its owner.
public sealed class SentinelCommandDefinition : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Name { get; set; }
    public string Description { get; set; } = string.Empty;
    public required string Instructions { get; set; }
    public string Areas { get; set; } = string.Empty;
}

// How SentinelGPT remembers for one person (29-11-26, the Mac tab's Memory sheet): whether it saves
// lasting facts without being asked, and whether a new chat recalls earlier ones. No row means both on.
public sealed class SentinelAgentPreference : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public bool RememberFacts { get; set; } = true;
    public bool RecallChats { get; set; } = true;
}

// One AI health routing check (29-11-26): how the configured model (labelling the requests itself)
// and SentinelGPT's router (choosing tool areas) scored on the 20 sample requests. RouterPassed is
// null when the embedding model couldn't be reached.
public sealed class SentinelRoutingScore : AuditableEntity
{
    public required string Model { get; set; }
    public int ModelPassed { get; set; }
    public int? RouterPassed { get; set; }
    public int Total { get; set; }
}

// A SentinelGPT miss (30-11-26, plan sentinelgpt-model-intelligence unit 9): a turn its owner showed was
// wrong (said so, undid its change, or asked another model). Private to its owner. Marked with what should
// have happened (ExpectedArea: the tool area that should have handled it, or "none" for a plain answer),
// it's re-tested against the current routing (LastPassed, LastTestedAt).
public sealed class SentinelMiss : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public Guid ConversationId { get; set; }
    public required string Question { get; set; }
    public string Answer { get; set; } = string.Empty;
    public string? Model { get; set; }
    public required string Kind { get; set; }
    public string? ExpectedArea { get; set; }
    public string? ExpectedNote { get; set; }
    public bool? LastPassed { get; set; }
    public DateTimeOffset? LastTestedAt { get; set; }
}

// A standing question (30-11-26, plan sentinelgpt-model-intelligence unit 11): "tell me when the Smith
// invoice is paid". Checked read-only as its owner every few minutes; when the answer turns to yes it
// tells them once (the bell and Web Push), then stops, unless Repeat. Private to its owner.
public sealed class SentinelStandingQuestion : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Question { get; set; }
    public bool Repeat { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public bool? LastYes { get; set; }
    public string? LastWhy { get; set; }
    public DateTimeOffset? FiredAt { get; set; }
    // A new id each time it fires, so the bell and Web Push treat each one as its own notice.
    public Guid? FiredId { get; set; }
}

// A SentinelGPT routine (29-11-26): one of a person's commands run for them on a schedule, read-only,
// with the answer written to a private Sentinel page of theirs (PageId). Days is a bit per weekday,
// Monday = 1 to Sunday = 64 (SentinelRoutineSchedule); MinuteOfDay is the server's local time.
public sealed class SentinelRoutine : AuditableEntity
{
    public required string OwnerUsername { get; set; }
    public required string Command { get; set; }
    public int Days { get; set; }
    public int MinuteOfDay { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset? LastRunAt { get; set; }
    // A new id each run, so the bell and Web Push treat every run as its own notice.
    public Guid? LastRunId { get; set; }
    public string? LastOutcome { get; set; }
    public bool LastFailed { get; set; }
    public Guid? PageId { get; set; }
}

public sealed class PodcastShow : AuditableEntity
{
    public required string Title { get; set; }
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string FeedUrl { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string AppleUrl { get; set; } = string.Empty;
    public string? ItunesId { get; set; }
    public DateTimeOffset? LastEpisodeRefreshAt { get; set; }
}

public sealed class PodcastEpisode : AuditableEntity
{
    public Guid PodcastShowId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AudioUrl { get; set; } = string.Empty;
    public int? DurationSeconds { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string ExternalId { get; set; } = string.Empty;
}

// A reference source (e.g. "clean-room" notes on how WordPress/Elementor-style features
// behave) that CmsKnowledgeEntry rows are grouped under. Key is a human-readable slug
// kept from the original hardcoded seed data, not used as a foreign key (entries
// reference Id).
public sealed class CmsKnowledgeSource : AuditableEntity
{
    public required string Key { get; set; }
    public required string Name { get; set; }
    public string LicenseNotes { get; set; } = string.Empty;
    public string UsageGuidance { get; set; } = string.Empty;
}

public sealed class CmsKnowledgeEntry : AuditableEntity
{
    public Guid SourceId { get; set; }
    public required string Capability { get; set; }
    public string WorkflowSummary { get; set; } = string.Empty;
    public string ImplementationHint { get; set; } = string.Empty;
    // Comma-separated (same convention as Article.Tags / WatchedTopic.Keywords).
    public string SuggestedBlocksCsv { get; set; } = string.Empty;
}

public static class AppGenerationRequestStatuses
{
    public const string Drafting = "Drafting";
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class AppGenerationMessageRoles
{
    public const string User = "User";
    public const string Assistant = "Assistant";
}

// An Author-initiated chat session that iteratively refines what pages should be added
// to TargetSiteId. GeneratedPagesJson holds the latest agreed-upon List<GeneratedPageSpec>
// (see Application.AppGeneration) snapshotted at each assistant turn - submitting for
// approval just freezes whatever that snapshot was at the time. Nothing is written to
// CmsPages until an Admin approves (see IAppGenerationService.ApproveAsync).
public sealed class AppGenerationRequest : AuditableEntity
{
    public Guid TargetSiteId { get; set; }
    public required string Title { get; set; }
    public string Status { get; set; } = AppGenerationRequestStatuses.Drafting;
    public string GeneratedPagesJson { get; set; } = "[]";
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public string RejectionReason { get; set; } = string.Empty;
    public ICollection<AppGenerationMessage> Messages { get; set; } = new List<AppGenerationMessage>();
}

// Append-only chat transcript row - CreatedAt/CreatedBy from AuditableEntity double as
// "when" and "who sent it" for User-role rows; Assistant-role rows use CreatedBy = "ollama".
public sealed class AppGenerationMessage : AuditableEntity
{
    public Guid AppGenerationRequestId { get; set; }
    public string Role { get; set; } = AppGenerationMessageRoles.User;
    public required string Content { get; set; }
    public AppGenerationRequest? Request { get; set; }
}

public static class LiveShowSessionStatuses
{
    public const string Live = "Live";
    public const string Ended = "Ended";
}

// A single broadcaster (Admin-only) going live to a handful of invited viewers over a
// direct WebRTC mesh (see LiveShowHub) - InviteToken is one shared link for every viewer
// of this session, not per-viewer, since the plan is a small trusted audience rather than
// public/anonymous discovery. Only one session is ever Live at a time in practice, but
// nothing here enforces that structurally - LiveShowService.StartSessionAsync ends any
// still-open prior session first.
public sealed class LiveShowSession : AuditableEntity
{
    public required string Title { get; set; }
    public string Status { get; set; } = LiveShowSessionStatuses.Live;
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public required string InviteToken { get; set; }
    public DateTimeOffset InviteExpiresAt { get; set; }
}

// One MediaRecorder-captured file per session, written by the broadcaster's own browser
// tab as it streams (see liveShow.js) and uploaded in sequential chunks to
// /admin/api/live-show/{sessionId}/recording-chunk, then finalized once the show ends.
public sealed class LiveShowRecording : AuditableEntity
{
    public Guid SessionId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public long FileSizeBytes { get; set; }
    public string ContentType { get; set; } = "video/webm";
}

// Apple-Podcasts-style per-user resume position - keyed by Username (not an AppUser FK)
// to match this codebase's existing convention of storing "who" as a plain string
// (CreatedBy/UpdatedBy), since there's no public visitor account system, only the
// Admin/Author/Contributor accounts already tracked that way everywhere else. One row per
// (Username, EpisodeId); IsCompleted flips true once playback nears the end (see
// PodcastListenProgressService for the exact threshold) or the browser reports "ended".
public sealed class PodcastListenProgress : AuditableEntity
{
    public Guid EpisodeId { get; set; }
    public required string Username { get; set; }
    public int PositionSeconds { get; set; }
    public int? DurationSeconds { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset LastPlayedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class AutomationWorkflowStatuses
{
    public const string Draft = "Draft";
    public const string Active = "Active";
    public const string Inactive = "Inactive";
}

public static class AutomationExecutionStatuses
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Canceled = "Canceled";
    public const string Waiting = "Waiting";
}

public static class AutomationExecutionModes
{
    public const string Manual = "Manual";
    public const string Webhook = "Webhook";
    public const string Schedule = "Schedule";
    public const string Retry = "Retry";
    public const string DatabaseTrigger = "DatabaseTrigger";
    public const string SubWorkflow = "SubWorkflow";
    public const string CrmDealStageChanged = "CrmDealStageChanged";
    public const string CmsPagePublished = "CmsPagePublished";
    public const string SentinelChatPromptSubmitted = "SentinelChatPromptSubmitted";
    public const string SupportTicketCreated = "SupportTicketCreated";
    public const string SupportTicketReplied = "SupportTicketReplied";
    public const string SupportTicketSlaBreached = "SupportTicketSlaBreached";
    public const string CmsFormSubmitted = "CmsFormSubmitted";
    public const string NewsArticlesFound = "NewsArticlesFound";
    public const string BiGoalCrossed = "BiGoalCrossed";
    public const string CivicBillStatusChanged = "CivicBillStatusChanged";
    public const string WikiPageChanged = "WikiPageChanged";
    public const string SocialPostPublished = "SocialPostPublished";
    // A sandboxed dry run of a past execution's recorded input against the current published
    // graph - see AutomationExecutionService.ReplayAsync. Never performs real side effects.
    public const string Replay = "Replay";
}

public sealed class AutomationWorkflow : AuditableEntity
{
    public required string Name { get; set; }
    public string Description { get; set; } = string.Empty;
    public string Status { get; set; } = AutomationWorkflowStatuses.Draft;
    public string ProjectName { get; set; } = string.Empty;
    public string TagsCsv { get; set; } = string.Empty;
    public int MaxConcurrentRuns { get; set; }
    public string ConcurrencyKey { get; set; } = string.Empty;
    public int RetentionDays { get; set; }
    public int CurrentVersion { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? LastExecutedAt { get; set; }
    public string? WebhookPath { get; set; }
    public int? ScheduleIntervalMinutes { get; set; }
    // When set, takes precedence over ScheduleIntervalMinutes for computing NextScheduledAt -
    // see CronSchedule.GetNextOccurrence. Synced from an enabled core.scheduleTrigger node's
    // cronExpression parameter on Publish, same pattern as ScheduleIntervalMinutes itself.
    public string? ScheduleCronExpression { get; set; }
    public DateTimeOffset? NextScheduledAt { get; set; }
    public long? NextScheduledAtUnixSeconds { get; set; }
    // Synced from an enabled "database.rowChangedTrigger" node's ParametersJson on Publish,
    // same pattern as WebhookPath/ScheduleIntervalMinutes being synced from their own trigger
    // nodes - see AutomationWorkflowService.PublishAsync. Null means this workflow has no
    // (enabled) database trigger.
    public Guid? TriggerWikiDatabaseId { get; set; }
    // Opt-in escape hatch for the documented no-chaining tradeoff: database.setRowProperty/
    // database.addRow normally save as actor "automation-engine" specifically so
    // WikiDatabaseService.SaveRowAsync skips re-firing database.rowChangedTrigger (preventing
    // infinite automation loops). When this is true, those two node handlers use a different
    // actor string instead ("automation-engine:chained"), which WikiDatabaseService's actor
    // check doesn't special-case, so downstream automations DO see the write. Default false -
    // an author must deliberately opt in per workflow, understanding the loop risk they're
    // accepting.
    public bool AllowDownstreamAutomationTriggers { get; set; }
    // Synced on Publish from the presence of an enabled "crm.dealStageChangedTrigger" /
    // "cms.pagePublishedTrigger" node, same cached-subscriber-lookup pattern as
    // TriggerWikiDatabaseId above - lets AutomationTriggerService find subscribers without
    // deserializing every active workflow's published snapshot.
    public bool TriggerCrmDealStageChanged { get; set; }
    public bool TriggerCmsPagePublished { get; set; }
    // Same cached-subscriber-lookup pattern, synced from an enabled
    // "sentinel.chatPromptSubmittedTrigger" node - fires whenever a user sends a SentinelGPT
    // chat message (see SentinelGptGenerationCoordinator).
    public bool TriggerSentinelChatPromptSubmitted { get; set; }
    // Same cached-subscriber-lookup pattern, synced from an enabled
    // "support.ticketCreatedTrigger" / "support.ticketRepliedTrigger" node.
    public bool TriggerSupportTicketCreated { get; set; }
    public bool TriggerSupportTicketReplied { get; set; }
    public bool TriggerSupportTicketSlaBreached { get; set; }
    // Same cached-subscriber-lookup pattern, synced from an enabled "cms.formSubmittedTrigger" node.
    public bool TriggerCmsFormSubmitted { get; set; }
    // Same pattern, synced from an enabled "news.articlesFoundTrigger" node (Media Watch).
    public bool TriggerNewsArticlesFound { get; set; }
    // Same pattern, synced from an enabled "bi.goalCrossedTrigger" node (BI Dashboards goals).
    public bool TriggerBiGoalCrossed { get; set; }
    // Same pattern, synced from an enabled "civic.billStatusChangedTrigger" node (Civic Watch).
    public bool TriggerCivicBillStatusChanged { get; set; }
    // Synced from an enabled "wiki.pageChangedTrigger" node's ParametersJson on Publish, same
    // pattern as TriggerWikiDatabaseId - a specific page id, not "any page", matching that
    // node's own single-target parameter shape. Null means this workflow has no (enabled) wiki
    // page trigger.
    public Guid? TriggerWikiPageId { get; set; }
    public bool TriggerSocialPostPublished { get; set; }
    public ICollection<AutomationNode> Nodes { get; set; } = new List<AutomationNode>();
    public ICollection<AutomationConnection> Connections { get; set; } = new List<AutomationConnection>();
    public ICollection<AutomationWorkflowVersion> Versions { get; set; } = new List<AutomationWorkflowVersion>();
}

public sealed class AutomationNode : AuditableEntity
{
    public Guid WorkflowId { get; set; }
    public required string Name { get; set; }
    public required string TypeKey { get; set; }
    public int TypeVersion { get; set; } = 1;
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public string ParametersJson { get; set; } = "{}";
    public Guid? CredentialId { get; set; }
    public bool IsDisabled { get; set; }
    public bool ContinueOnFail { get; set; }
    public bool RetryOnFail { get; set; }
    public int MaxTries { get; set; } = 1;
    public int WaitBetweenTriesMs { get; set; }
    public int TimeoutMs { get; set; }
    public string Notes { get; set; } = string.Empty;
    public string? PinnedOutputJson { get; set; }
    public AutomationWorkflow? Workflow { get; set; }
}

public sealed class AutomationConnection : AuditableEntity
{
    public Guid WorkflowId { get; set; }
    public Guid SourceNodeId { get; set; }
    public string SourceOutput { get; set; } = "main";
    public Guid TargetNodeId { get; set; }
    public string TargetInput { get; set; } = "main";
    public AutomationWorkflow? Workflow { get; set; }
}

public sealed class AutomationWorkflowVersion : AuditableEntity
{
    public Guid WorkflowId { get; set; }
    public int VersionNumber { get; set; }
    public string SnapshotJson { get; set; } = "{}";
    public string ChangeSummary { get; set; } = string.Empty;
    public AutomationWorkflow? Workflow { get; set; }
}

public sealed class AutomationCredential : AuditableEntity
{
    public required string Name { get; set; }
    public required string TypeKey { get; set; }
    public string ProtectedData { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class AutomationExecution : AuditableEntity
{
    public Guid WorkflowId { get; set; }
    public int WorkflowVersion { get; set; }
    public string Mode { get; set; } = AutomationExecutionModes.Manual;
    public string Status { get; set; } = AutomationExecutionStatuses.Queued;
    public string InputJson { get; set; } = "{}";
    public string OutputJson { get; set; } = "{}";
    public string ErrorMessage { get; set; } = string.Empty;
    public DateTimeOffset? StartedAt { get; set; }
    public long? StartedAtUnixSeconds { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public long? FinishedAtUnixSeconds { get; set; }
    public Guid? RetryOfExecutionId { get; set; }
    public string PendingStateJson { get; set; } = "{}";
    public long? HeartbeatAtUnixSeconds { get; set; }
    public Guid? WaitingNodeId { get; set; }
    public string? WaitingNodeName { get; set; }
    public string? WaitingNodeTypeKey { get; set; }
    public string? WaitingInputJson { get; set; }
    public DateTimeOffset? ResumeAt { get; set; }
    public long? ResumeAtUnixSeconds { get; set; }
    public string? ResumeToken { get; set; }
    public AutomationWorkflow? Workflow { get; set; }
    public ICollection<AutomationNodeExecution> NodeExecutions { get; set; } = new List<AutomationNodeExecution>();
}

public sealed class AutomationNodeExecution : AuditableEntity
{
    public Guid ExecutionId { get; set; }
    public Guid NodeId { get; set; }
    public string NodeName { get; set; } = string.Empty;
    public string NodeTypeKey { get; set; } = string.Empty;
    public string Status { get; set; } = AutomationExecutionStatuses.Queued;
    public int Attempt { get; set; } = 1;
    public string InputJson { get; set; } = "{}";
    public string OutputJson { get; set; } = "{}";
    public string ErrorMessage { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public long StartedAtUnixSeconds { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public long? FinishedAtUnixSeconds { get; set; }
    public bool IsPinnedOutput { get; set; }
    // True when this node's OutputJson was substituted from a prior execution's recorded output
    // rather than actually run - see AutomationExecutionService.ReplayAsync / IsDryRun. Only ever
    // set on a node with a real external side effect (HTTP, CRM/CMS writes, AI calls, etc.);
    // pure data/flow nodes always run for real even during a dry run.
    public bool IsSimulated { get; set; }
    public AutomationExecution? Execution { get; set; }
}

// Marks one failed AutomationExecution as "seen and handled" from the Recent Failures panel -
// a separate overlay rather than a field on AutomationExecution itself, so the execution
// remains an untouched audit record (what actually happened, when) while "has anyone dealt
// with this" is tracked independently. Acknowledging is a single, workspace-wide signal:
// respected by both the Automation page's own list and Mission Control's snapshot, so
// dismissing a failure in one place doesn't leave it still nagging in the other. One row per
// ExecutionId (enforced by a unique index) - acknowledging twice is a no-op, not a duplicate.
public sealed class AutomationFailureAcknowledgement : AuditableEntity
{
    public Guid ExecutionId { get; set; }
    public AutomationExecution? Execution { get; set; }
}


// A point-in-time copy of a workflow's editable draft (node positions/notes included, unlike
// the position-free publish snapshot in AutomationWorkflowVersion), captured via
// AutomationTemplateService.CreateFromWorkflowAsync. Instantiating a template always mints
// fresh node/connection identities (AutomationWorkflowService.CreateFromGraphAsync) so the new
// workflow is fully independent of both the source workflow and every other instantiation -
// same convention as SentinelDatabaseTemplate/SentinelPageTemplate.
public sealed class AutomationWorkflowTemplate : AuditableEntity
{
    public required string Name { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string TagsCsv { get; set; } = string.Empty;
    public string SnapshotJson { get; set; } = "{}";
}

// Congressional Record floor-proceedings text for a single chamber/day, "saved for future
// reference" per the Civic Watch floor-status feature - official but same-day-delayed, not
// live-synced captioning. One row per (Chamber, SessionDate); FederalCivicFeedService
// upserts on its hourly cadence rather than inserting duplicates. SessionDate is stored at
// UTC midnight - per this app's SQLite/EF Core convention, DateTimeOffset range/order
// queries can't translate server-side, so any lookup materializes then filters client-side.
public sealed class CongressionalFloorTranscript : AuditableEntity
{
    public required string Chamber { get; set; }
    public DateTimeOffset SessionDate { get; set; }
    public required string SourceUrl { get; set; }
    public required string FullText { get; set; }
    public string Excerpt { get; set; } = string.Empty;
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
}

// Part 4.8 (mobile push approvals) - server-side readiness only. This table and the
// IPushNotificationSender abstraction it backs are the concrete contract a MAUI client can
// register against and poll today (GET /admin/api/mobile/approvals/pending), but no real push
// delivery is wired up: that needs APNs/FCM credentials and the separate MAUI client project,
// neither available/verified in this session. NoOpPushNotificationSender logs instead of
// sending, so that gap stays visible rather than silently pretending delivery happened.
public sealed class MobileDeviceRegistration : AuditableEntity
{
    public required string Username { get; set; }
    public required string Platform { get; set; }

    // Protected via ISecretProtector (Data Protection), not plaintext - a push token is a live,
    // unique identifier for a person's device. Protection is non-deterministic (a random IV per
    // call), so it can't be looked up by equality against a freshly-protected value - that's what
    // PushTokenHash is for.
    public required string PushToken { get; set; }

    // A deterministic SHA-256 hash of the raw token, used only for the register/unregister
    // lookup - never reversed, never displayed. Rows written before this column existed have an
    // empty hash and simply won't match a future lookup; re-registering that device (which
    // happens routinely on app relaunch) creates one fresh, correctly-hashed row rather than
    // requiring a backfill migration for a table with no working consumer yet (see the class
    // comment: push delivery itself isn't wired up).
    public string PushTokenHash { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;
    public DateTimeOffset RegisteredAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
}
