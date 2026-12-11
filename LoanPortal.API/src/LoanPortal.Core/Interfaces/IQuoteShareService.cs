using LoanPortal.Core.Entities;
using LoanPortal.Shared.Enum;

namespace LoanPortal.Core.Interfaces
{
    public interface IQuoteShareService
    {
        Task<QuoteAccess> GetAccessAsync(PreApprovalDocument quote, Guid userId);

        Task<QuoteAccess> EnsureAccessAsync(PreApprovalDocument quote, QuoteAccess required);

        Task<PreApprovalDocument> EnsureAccessAsync(Guid preApprovalId, QuoteAccess required);

        Task<List<ShareableUserDTO>> GetShareableUsers(Guid? preApprovalId, string? search);

        Task<List<QuoteShareUserDTO>> GetShares(Guid preApprovalId);

        Task<List<QuoteShareUserDTO>> ShareQuote(ShareQuoteRequest request);

        Task<QuoteShareUserDTO> UpdatePermission(UpdateSharePermissionRequest request);

        Task RemoveShare(RemoveQuoteShareRequest request);
    }
}
