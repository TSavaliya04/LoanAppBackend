using LoanPortal.Core.Entities;
using LoanPortal.Core.Interfaces;
using LoanPortal.Shared.Enum;

namespace LoanPortal.Core.Services.Notifications.Handlers
{
    public class QuoteSharedHandler : INotificationEventHandler
    {
        public NotificationType HandledType => NotificationType.QuoteShared;

        public Task<IEnumerable<NotificationDocument>> BuildNotificationsAsync(NotificationContext context)
        {
            var actorName    = $"{context.Actor.FirstName} {context.Actor.LastName}".Trim();
            var metadata     = NotificationMetadataHelper.BuildMetadata(context.Quote, actorName);
            var borrowerName = NotificationMetadataHelper.GetBorrowerName(context.Quote);

            var notifications = context.CompanyMates.Select(recipient => new NotificationDocument
            {
                Id              = Guid.NewGuid(),
                UserId          = recipient.Id,
                Type            = NotificationType.QuoteShared,
                Title           = "Quote Shared With You",
                Message         = $"{actorName} shared a quote for {borrowerName} with you.",
                IsRead          = false,
                CreatedAt       = DateTime.UtcNow,
                RelatedEntityId = context.Quote.Id,
                Metadata        = metadata
            });

            return Task.FromResult<IEnumerable<NotificationDocument>>(notifications.ToList());
        }
    }
}
