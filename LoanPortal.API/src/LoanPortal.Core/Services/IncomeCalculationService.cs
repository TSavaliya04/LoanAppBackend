using LoanPortal.Core.Entities;
using LoanPortal.Core.Interfaces;
using LoanPortal.Core.Repositories;
using LoanPortal.Shared.Enum;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LoanPortal.Core.Services
{
    public class IncomeCalculationService : IIncomeCalculationService
    {
        private readonly IIncomeCalculationRepository _repository;
        private readonly IQuoteShareService _quoteShareService;

        public IncomeCalculationService(IIncomeCalculationRepository repository, IQuoteShareService quoteShareService)
        {
            _repository = repository;
            _quoteShareService = quoteShareService;
        }

        public async Task<IncomeCalculationDocument?> GetById(Guid id)
        {
            var doc = await _repository.GetByIdAsync(id);
            if (doc != null)
                await EnsureQuoteAccessAsync(new[] { doc.PreApprovalId }, QuoteAccess.View);
            return doc;
        }

        public async Task<List<IncomeCalculationDocument>> GetByScenarioId(Guid scenarioId)
        {
            var docs = await _repository.GetByScenarioIdAsync(scenarioId);
            await EnsureQuoteAccessAsync(docs.Select(d => d.PreApprovalId), QuoteAccess.View);
            return docs;
        }

        public async Task<IncomeCalculationDocument> Save(IncomeCalculationDocument doc)
        {
            await EnsureQuoteAccessAsync(new[] { doc.PreApprovalId }, QuoteAccess.Edit);
            doc.Id = Guid.NewGuid();
            doc.CreatedAt = DateTime.UtcNow;
            doc.UpdatedAt = DateTime.UtcNow;
            await _repository.InsertAsync(doc);
            return doc;
        }

        public async Task<IncomeCalculationDocument> Update(Guid id, IncomeCalculationDocument doc)
        {
            var existing = await _repository.GetByIdAsync(id);
            var quoteIds = new List<Guid> { doc.PreApprovalId };
            if (existing != null)
                quoteIds.Add(existing.PreApprovalId);
            await EnsureQuoteAccessAsync(quoteIds, QuoteAccess.Edit);

            doc.UpdatedAt = DateTime.UtcNow;
            await _repository.UpdateAsync(id, doc);
            return doc;
        }

        public async Task DeleteById(Guid id)
        {
            var existing = await _repository.GetByIdAsync(id);
            if (existing != null)
                await EnsureQuoteAccessAsync(new[] { existing.PreApprovalId }, QuoteAccess.Edit);
            await _repository.DeleteByIdAsync(id);
        }

        public async Task DeleteByScenarioId(Guid scenarioId)
        {
            var docs = await _repository.GetByScenarioIdAsync(scenarioId);
            await EnsureQuoteAccessAsync(docs.Select(d => d.PreApprovalId), QuoteAccess.Edit);
            await _repository.DeleteByScenarioIdAsync(scenarioId);
        }

        // Called by PreApprovalService.DeletePreApproval after it has checked ownership.
        public async Task DeleteByPreApprovalId(Guid preApprovalId)
        {
            await _repository.DeleteByPreApprovalIdAsync(preApprovalId);
        }

        // Records saved without a PreApprovalId cannot be tied to a quote, so they are not checked.
        private async Task EnsureQuoteAccessAsync(IEnumerable<Guid> preApprovalIds, QuoteAccess required)
        {
            foreach (var preApprovalId in preApprovalIds.Where(id => id != Guid.Empty).Distinct())
                await _quoteShareService.EnsureAccessAsync(preApprovalId, required);
        }
    }
}
