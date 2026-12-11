using LoanPortal.Core.Entities;
using LoanPortal.Core.Interfaces;
using LoanPortal.Core.Repositories;
using LoanPortal.Shared.Enum;
using Microsoft.Extensions.Logging;

namespace LoanPortal.Core.Services
{
    public class NotificationService : INotificationService
    {
        private readonly IEnumerable<INotificationEventHandler> _handlers;
        private readonly INotificationRepository _notificationRepo;
        private readonly IUserRepository _userRepo;
        private readonly IFcmService _fcmService;
        private readonly IQuoteShareRepository _quoteShareRepo;
        private readonly ILogger<NotificationService> _logger;

        public NotificationService(
            IEnumerable<INotificationEventHandler> handlers,
            INotificationRepository notificationRepo,
            IUserRepository userRepo,
            IFcmService fcmService,
            IQuoteShareRepository quoteShareRepo,
            ILogger<NotificationService> logger)
        {
            _handlers         = handlers;
            _notificationRepo = notificationRepo;
            _userRepo         = userRepo;
            _fcmService       = fcmService;
            _quoteShareRepo   = quoteShareRepo;
            _logger           = logger;
        }

        // ── Event triggers ──────────────────────────────────────────────────

        public async Task NotifyQuoteCreatedAsync(PreApprovalDocument quote, UserEntity creator, bool sendPush = true)
        {
            try
            {
                // Creator notification — no company-mates needed
                var context = new NotificationContext
                {
                    Type         = NotificationType.QuoteCreated,
                    Quote        = quote,
                    Actor        = creator,
                    CompanyMates = new List<UserEntity>(),
                    SendPush     = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                // Notification failure must never break the quote operation
                Console.WriteLine($"[NotificationService] NotifyQuoteCreatedAsync failed: {ex.Message}");
            }
        }

        public async Task NotifyQuoteUpdatedAsync(PreApprovalDocument quote, UserEntity actor, bool sendPush = true)
        {
            try
            {
                var companyMates = await GetQuoteParticipantsAsync(quote, actor);
                var context = new NotificationContext
                {
                    Type         = NotificationType.QuoteUpdated,
                    Quote        = quote,
                    Actor        = actor,
                    CompanyMates = companyMates,
                    SendPush     = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] NotifyQuoteUpdatedAsync failed: {ex.Message}");
            }
        }

        public async Task NotifyQuoteStatusChangedAsync(
            PreApprovalDocument quote, UserEntity actor, int oldStatus, int newStatus, bool sendPush = true)
        {
            try
            {
                var companyMates = await GetQuoteParticipantsAsync(quote, actor);
                var context = new NotificationContext
                {
                    Type         = NotificationType.QuoteStatusChanged,
                    Quote        = quote,
                    Actor        = actor,
                    CompanyMates = companyMates,
                    OldStatus    = oldStatus,
                    NewStatus    = newStatus,
                    SendPush     = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to send QuoteStatusChanged notification for quote {QuoteId} ({OldStatus} -> {NewStatus}).",
                    quote.Id, oldStatus, newStatus);
            }
        }

        public async Task NotifyQuoteSharedAsync(
            PreApprovalDocument quote, UserEntity actor, List<Guid> recipientUserIds, bool sendPush = true)
        {
            try
            {
                var recipients = recipientUserIds == null || recipientUserIds.Count == 0
                    ? new List<UserEntity>()
                    : (await _userRepo.GetUsersByIds(recipientUserIds.Distinct().ToList()))
                        .Where(u => u.IsActive && u.Id != actor.Id)
                        .ToList();

                var context = new NotificationContext
                {
                    Type         = NotificationType.QuoteShared,
                    Quote        = quote,
                    Actor        = actor,
                    CompanyMates = recipients,
                    SendPush     = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send QuoteShared notification for quote {QuoteId}.", quote.Id);
            }
        }

        public async Task NotifyEmploymentSubmittedAsync(
            Guid quoteId, BorrowerEmploymentDetails draft, UserEntity loanOfficer, bool sendPush = true)
        {
            try
            {
                var context = new NotificationContext
                {
                    Type            = NotificationType.BorrowerSubmittedEmployment,
                    QuoteId         = quoteId,
                    EmploymentDraft = draft,
                    Actor           = loanOfficer, // LO is the recipient, so we'll use them here as the actor/recipient combo
                    CompanyMates    = new List<UserEntity>(),
                    SendPush        = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] NotifyEmploymentSubmittedAsync failed: {ex.Message}");
            }
        }

        public async Task NotifyBorrowerCreatedViaLinkAsync(UserEntity borrower, UserEntity loanOfficer, bool sendPush = true)
        {
            try
            {
                var context = new NotificationContext
                {
                    Type            = NotificationType.BorrowerCreatedViaLink,
                    CreatedBorrower = borrower,
                    Actor           = loanOfficer, // LO is the recipient
                    CompanyMates    = new List<UserEntity>(),
                    SendPush        = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] NotifyBorrowerCreatedViaLinkAsync failed: {ex.Message}");
            }
        }

        public async Task NotifyXmlImportCompletedAsync(ImportJobDocument job, UserEntity user, bool sendPush = true)
        {
            try
            {
                var context = new NotificationContext
                {
                    Type = NotificationType.XmlImportCompleted,
                    ImportJob = job,
                    Actor = user,
                    CompanyMates = new List<UserEntity>(),
                    SendPush = sendPush
                };
                await DispatchAsync(context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] NotifyXmlImportCompletedAsync failed: {ex.Message}");
            }
        }

        // ── Read / management ───────────────────────────────────────────────

        public Task<List<NotificationDocument>> GetNotificationsAsync(Guid userId, int pageSize, int pageNumber, bool? isRead = null)
            => _notificationRepo.GetByUserIdAsync(userId, pageSize, pageNumber, isRead);

        public Task<int> GetUnreadCountAsync(Guid userId)
            => _notificationRepo.GetUnreadCountAsync(userId);

        public Task MarkAsReadAsync(Guid notificationId, Guid userId)
            => _notificationRepo.MarkAsReadAsync(notificationId, userId);

        public Task MarkAllAsReadAsync(Guid userId)
            => _notificationRepo.MarkAllAsReadAsync(userId);

        // ── Private helpers ─────────────────────────────────────────────────

        /// <summary>
        /// Routes the context to the correct handler, persists the resulting notifications,
        /// and fires FCM push to each recipient that has a registered token (if SendPush is true).
        /// </summary>
        private async Task DispatchAsync(NotificationContext context)
        {
            var handler = _handlers.FirstOrDefault(h => h.HandledType == context.Type);
            if (handler == null)
            {
                Console.WriteLine($"[NotificationService] No handler registered for {context.Type}");
                return;
            }

            var notifications = (await handler.BuildNotificationsAsync(context)).ToList();
            if (!notifications.Any()) return;

            // Persist all to MongoDB
            await _notificationRepo.InsertManyAsync(notifications);

            // Respect the SendPush flag from the caller
            if (!context.SendPush) return;

            // Determine push recipients and their tokens
            // For QuoteCreated, BorrowerSubmittedEmployment, and BorrowerCreatedViaLink: actor is the recipient
            var pushRecipients = (context.Type == NotificationType.QuoteCreated || 
                                  context.Type == NotificationType.BorrowerSubmittedEmployment ||
                                  context.Type == NotificationType.BorrowerCreatedViaLink ||
                                  context.Type == NotificationType.XmlImportCompleted)
                ? new List<UserEntity> { context.Actor }
                : context.CompanyMates;

            var fcmTokens = pushRecipients
                .Where(u => !string.IsNullOrWhiteSpace(u.FcmToken))
                .Select(u => u.FcmToken!)
                .ToList();

            if (fcmTokens.Any())
            {
                var title   = notifications.First().Title;
                var message = notifications.First().Message;
                var data    = notifications.First().Metadata;
                await _fcmService.SendMulticastAsync(fcmTokens, title, message, data);
            }
        }

        // Everyone who can open the quote (owner + users it is shared with), minus the actor.
        private async Task<List<UserEntity>> GetQuoteParticipantsAsync(PreApprovalDocument quote, UserEntity actor)
        {
            var shares = await _quoteShareRepo.GetByPreApprovalIdAsync(quote.Id);
            var userIds = shares.Select(s => s.SharedWithUserId)
                .Append(quote.UserId)
                .Where(id => id != actor.Id && id != Guid.Empty)
                .Distinct()
                .ToList();

            if (userIds.Count == 0)
                return new List<UserEntity>();

            return (await _userRepo.GetUsersByIds(userIds))
                .Where(u => u.IsActive)
                .ToList();
        }
    }
}

