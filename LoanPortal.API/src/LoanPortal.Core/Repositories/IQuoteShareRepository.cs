using LoanPortal.Core.Entities;

namespace LoanPortal.Core.Repositories
{
    public interface IQuoteShareRepository
    {
        Task<List<QuoteShareDocument>> GetByPreApprovalIdAsync(Guid preApprovalId);

        Task<QuoteShareDocument?> GetAsync(Guid preApprovalId, Guid sharedWithUserId);

        Task<List<QuoteShareDocument>> GetBySharedWithUserAsync(Guid sharedWithUserId);

        Task<Dictionary<Guid, int>> GetShareCountsAsync(IEnumerable<Guid> preApprovalIds);

        Task<bool> UpsertAsync(QuoteShareDocument share);

        Task<bool> DeleteAsync(Guid preApprovalId, Guid sharedWithUserId);

        Task DeleteByPreApprovalIdsAsync(IEnumerable<Guid> preApprovalIds);

        Task DeleteBySharedWithUserAsync(Guid sharedWithUserId);
    }
}
