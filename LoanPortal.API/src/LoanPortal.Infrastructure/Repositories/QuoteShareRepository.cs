using LoanPortal.Core.Entities;
using LoanPortal.Core.Repositories;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace LoanPortal.Infrastructure.Repositories
{
    public class QuoteShareRepository : IQuoteShareRepository
    {
        private readonly IMongoCollection<QuoteShareDocument> _collection;
        private readonly ILogger<QuoteShareRepository> _logger;

        private static FilterDefinitionBuilder<QuoteShareDocument> Filter => Builders<QuoteShareDocument>.Filter;

        public QuoteShareRepository(MongoDbContext context, ILogger<QuoteShareRepository> logger)
        {
            _collection = context.QuoteShares;
            _logger = logger;

            var keys = Builders<QuoteShareDocument>.IndexKeys;
            _collection.Indexes.CreateManyAsync(new[]
            {
                // One share per (quote, user); also serves lookups by quote
                new CreateIndexModel<QuoteShareDocument>(
                    keys.Ascending(s => s.PreApprovalId).Ascending(s => s.SharedWithUserId),
                    new CreateIndexOptions { Unique = true, Background = true, Name = "uq_preApprovalId_sharedWithUserId" }),

                // "Shared with me" lists and cleanup when a user leaves
                new CreateIndexModel<QuoteShareDocument>(
                    keys.Ascending(s => s.SharedWithUserId),
                    new CreateIndexOptions { Background = true, Name = "idx_sharedWithUserId" }),

                new CreateIndexModel<QuoteShareDocument>(
                    keys.Ascending(s => s.OwnerUserId),
                    new CreateIndexOptions { Background = true, Name = "idx_ownerUserId" })
            });
        }

        public async Task<List<QuoteShareDocument>> GetByPreApprovalIdAsync(Guid preApprovalId)
        {
            try
            {
                return await _collection
                    .Find(Filter.Eq(s => s.PreApprovalId, preApprovalId))
                    .SortBy(s => s.CreatedAt)
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load shares for pre-approval {PreApprovalId}.", preApprovalId);
                throw;
            }
        }

        public async Task<QuoteShareDocument?> GetAsync(Guid preApprovalId, Guid sharedWithUserId)
        {
            try
            {
                return await _collection
                    .Find(ByQuoteAndUser(preApprovalId, sharedWithUserId))
                    .FirstOrDefaultAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load share of pre-approval {PreApprovalId} for user {UserId}.", preApprovalId, sharedWithUserId);
                throw;
            }
        }

        public async Task<List<QuoteShareDocument>> GetBySharedWithUserAsync(Guid sharedWithUserId)
        {
            try
            {
                return await _collection
                    .Find(Filter.Eq(s => s.SharedWithUserId, sharedWithUserId))
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load pre-approvals shared with user {UserId}.", sharedWithUserId);
                throw;
            }
        }

        public async Task<Dictionary<Guid, int>> GetShareCountsAsync(IEnumerable<Guid> preApprovalIds)
        {
            try
            {
                var ids = preApprovalIds?.Distinct().ToList() ?? new List<Guid>();
                if (ids.Count == 0) return new Dictionary<Guid, int>();

                var counts = await _collection.Aggregate()
                    .Match(Filter.In(s => s.PreApprovalId, ids))
                    .Group(s => s.PreApprovalId, g => new { PreApprovalId = g.Key, Count = g.Count() })
                    .ToListAsync();

                return counts.ToDictionary(c => c.PreApprovalId, c => c.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to count shares for {Count} pre-approval(s).", preApprovalIds?.Count() ?? 0);
                throw;
            }
        }

        public async Task<bool> UpsertAsync(QuoteShareDocument share)
        {
            try
            {
                var now = DateTime.UtcNow;
                var update = Builders<QuoteShareDocument>.Update
                    .Set(s => s.CanEdit, share.CanEdit)
                    .Set(s => s.SharedByUserId, share.SharedByUserId)
                    .Set(s => s.UpdatedAt, now)
                    .SetOnInsert(s => s.Id, share.Id == Guid.Empty ? Guid.NewGuid() : share.Id)
                    .SetOnInsert(s => s.OwnerUserId, share.OwnerUserId)
                    .SetOnInsert(s => s.CreatedAt, now);

                var result = await _collection.UpdateOneAsync(
                    ByQuoteAndUser(share.PreApprovalId, share.SharedWithUserId),
                    update,
                    new UpdateOptions { IsUpsert = true });

                return result.UpsertedId != null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to share pre-approval {PreApprovalId} with user {UserId}.", share.PreApprovalId, share.SharedWithUserId);
                throw;
            }
        }

        public async Task<bool> DeleteAsync(Guid preApprovalId, Guid sharedWithUserId)
        {
            try
            {
                var result = await _collection.DeleteOneAsync(ByQuoteAndUser(preApprovalId, sharedWithUserId));
                return result.DeletedCount > 0;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove share of pre-approval {PreApprovalId} for user {UserId}.", preApprovalId, sharedWithUserId);
                throw;
            }
        }

        public async Task DeleteByPreApprovalIdsAsync(IEnumerable<Guid> preApprovalIds)
        {
            try
            {
                var ids = preApprovalIds?.Distinct().ToList() ?? new List<Guid>();
                if (ids.Count == 0) return;

                await _collection.DeleteManyAsync(Filter.In(s => s.PreApprovalId, ids));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove shares for {Count} pre-approval(s).", preApprovalIds?.Count() ?? 0);
                throw;
            }
        }

        public async Task DeleteBySharedWithUserAsync(Guid sharedWithUserId)
        {
            try
            {
                var result = await _collection.DeleteManyAsync(Filter.Eq(s => s.SharedWithUserId, sharedWithUserId));
                _logger.LogInformation("Removed {Count} quote share(s) made with user {UserId}.", result.DeletedCount, sharedWithUserId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove quote shares made with user {UserId}.", sharedWithUserId);
                throw;
            }
        }

        private static FilterDefinition<QuoteShareDocument> ByQuoteAndUser(Guid preApprovalId, Guid sharedWithUserId) =>
            Filter.And(
                Filter.Eq(s => s.PreApprovalId, preApprovalId),
                Filter.Eq(s => s.SharedWithUserId, sharedWithUserId));
    }
}
