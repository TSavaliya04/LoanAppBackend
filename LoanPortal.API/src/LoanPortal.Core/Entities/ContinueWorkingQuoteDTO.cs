using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LoanPortal.Shared.Enum;

namespace LoanPortal.Core.Entities
{
    public class ContinueWorkingQuoteDTO
    {
        public Guid PreApprovalId { get; set; }
        public string BorrowerName { get; set; }
        public string LoanType { get; set; }
        public string LoanProgram { get; set; }
        public string OwnerName { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string UpdatedBy { get; set; }
        public int TotalScenarios { get; set; }
        public bool IsCreatedByBorrower { get; set; }
        public bool IsViewedByLO { get; set; }
        public bool IsOwner { get; set; }
        public bool CanEdit { get; set; }
        public int SharedWithCount { get; set; }
        public string? SharedByName { get; set; }
    }

    public class PagedContinueWorkingQuotesDTO
    {
        public List<ContinueWorkingQuoteDTO> Items { get; set; } = new List<ContinueWorkingQuoteDTO>();
        public int TotalCount { get; set; }
        public int PageNumber { get; set; }
        public int PageSize { get; set; }
    }

    public class GetContinueWorkingRequest : DefaultRequest
    {
        /// <summary>0 = all statuses, any other value filters by that ApplicationStatus</summary>
        public int? Status { get; set; }

        public QuoteListScope Scope { get; set; } = QuoteListScope.All;
    }

    public class GetContinueWorkingRequestWrapper
    {
        public GetContinueWorkingRequest Params { get; set; }
    }
}
