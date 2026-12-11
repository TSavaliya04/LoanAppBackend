using MongoDB.Bson.Serialization.Attributes;

namespace LoanPortal.Core.Entities
{
    [BsonIgnoreExtraElements]
    public class QuoteShareDocument
    {
        [BsonId]
        public Guid Id { get; set; }

        [BsonElement("preApprovalId")]
        public Guid PreApprovalId { get; set; }

        [BsonElement("ownerUserId")]
        public Guid OwnerUserId { get; set; }

        [BsonElement("sharedWithUserId")]
        public Guid SharedWithUserId { get; set; }

        [BsonElement("sharedByUserId")]
        public Guid SharedByUserId { get; set; }

        [BsonElement("canEdit")]
        public bool CanEdit { get; set; }

        [BsonElement("createdAt")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [BsonElement("updatedAt")]
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public class ShareQuoteRequest
    {
        public Guid PreApprovalId { get; set; }
        public List<ShareQuoteUserRequest> Users { get; set; } = new();
    }

    public class ShareQuoteUserRequest
    {
        public Guid UserId { get; set; }
        public bool CanEdit { get; set; }
    }

    public class UpdateSharePermissionRequest
    {
        public Guid PreApprovalId { get; set; }
        public Guid UserId { get; set; }
        public bool CanEdit { get; set; }
    }

    public class RemoveQuoteShareRequest
    {
        public Guid PreApprovalId { get; set; }
        public Guid UserId { get; set; }
    }

    public class QuoteShareUserDTO
    {
        public Guid UserId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Profile { get; set; }
        public bool CanEdit { get; set; }
        public DateTime SharedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    public class ShareableUserDTO
    {
        public Guid UserId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Profile { get; set; }
        public bool IsShared { get; set; }
        public bool CanEdit { get; set; }
    }
}
