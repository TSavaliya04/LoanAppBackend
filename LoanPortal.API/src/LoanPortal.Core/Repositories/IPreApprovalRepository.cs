using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LoanPortal.Core.Entities;
using MongoDB.Bson;

namespace LoanPortal.Core.Repositories
{
    public interface IPreApprovalRepository
    {
        Task<PreApprovalDocument> GetByIdAsync(Guid id);
        Task InsertAsync(PreApprovalDocument doc);
        Task UpdateAsync(Guid id, PreApprovalDocument doc);
        Task DeleteAsync(Guid id);
        Task DeleteManyAsync(List<Guid> ids);
        Task<List<PreApprovalDocument>> GetAllAsync(Guid userId);
        Task<List<PreApprovalDocument>> GetByMonth(Guid userId, int month, int year);
        Task<List<PreApprovalDocument>> GetByDateRange(Guid? teamId, Guid? userId, DateTime startDate, DateTime endDate);
        Task<List<PreApprovalDocument>> GetByPreApprovedDateRange(Guid? teamId, Guid? userId, DateTime startDate, DateTime endDate);
        Task<List<PreApprovalDocument>> GetByDateRangeAdmin(DateTime startDate, DateTime endDate);
        Task<List<PreApprovalDocument>> GetByStatusChangeDateRange(DateTime startDate, DateTime endDate);
        Task<(List<PreApprovalDocument> Items, int TotalCount)> GetRecentQuotesAsync(Guid userId, List<Guid> sharedPreApprovalIds, GetContinueWorkingRequest request);
        Task<List<BsonDocument>> GetClosedEscrowAggregated(DateTime startDate, DateTime endDate, HashSet<Guid>? companyUserIds = null);
    }
}
