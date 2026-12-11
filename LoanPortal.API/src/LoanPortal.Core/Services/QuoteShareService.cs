using LoanPortal.Core.Entities;
using LoanPortal.Core.Exceptions;
using LoanPortal.Core.Interfaces;
using LoanPortal.Core.Repositories;
using LoanPortal.Shared.Constants;
using LoanPortal.Shared.Enum;
using Microsoft.Extensions.Logging;

namespace LoanPortal.Core.Services
{
    public class QuoteShareService : IQuoteShareService
    {
        private readonly ILoginUserDetails _loginUserDetails;
        private readonly IPreApprovalRepository _preApprovalRepository;
        private readonly IQuoteShareRepository _quoteShareRepository;
        private readonly IUserRepository _userRepository;
        private readonly INotificationService _notificationService;
        private readonly ILogger<QuoteShareService> _logger;

        public QuoteShareService(
            ILoginUserDetails loginUserDetails,
            IPreApprovalRepository preApprovalRepository,
            IQuoteShareRepository quoteShareRepository,
            IUserRepository userRepository,
            INotificationService notificationService,
            ILogger<QuoteShareService> logger)
        {
            _loginUserDetails = loginUserDetails;
            _preApprovalRepository = preApprovalRepository;
            _quoteShareRepository = quoteShareRepository;
            _userRepository = userRepository;
            _notificationService = notificationService;
            _logger = logger;
        }

        public async Task<QuoteAccess> GetAccessAsync(PreApprovalDocument quote, Guid userId)
        {
            if (quote == null || userId == Guid.Empty)
                return QuoteAccess.None;

            if (quote.UserId == userId)
                return QuoteAccess.Owner;

            var share = await _quoteShareRepository.GetAsync(quote.Id, userId);
            if (share == null)
                return QuoteAccess.None;

            return share.CanEdit ? QuoteAccess.Edit : QuoteAccess.View;
        }

        public async Task<QuoteAccess> EnsureAccessAsync(PreApprovalDocument quote, QuoteAccess required)
        {
            var access = await GetAccessAsync(quote, _loginUserDetails.UserID);
            if (access < required)
                throw new ForbiddenException(BuildAccessDeniedMessage(access, required));

            return access;
        }

        public async Task<PreApprovalDocument> EnsureAccessAsync(Guid preApprovalId, QuoteAccess required)
        {
            var quote = await _preApprovalRepository.GetByIdAsync(preApprovalId);
            if (quote?.Id == null || quote.Id == Guid.Empty)
                throw new NotFoundException($"Pre Approval with ID {preApprovalId} was not found.");

            await EnsureAccessAsync(quote, required);
            return quote;
        }

        public async Task<List<ShareableUserDTO>> GetShareableUsers(Guid? preApprovalId, string? search)
        {
            var me = await GetCurrentUserAsync();

            var shares = new Dictionary<Guid, QuoteShareDocument>();
            var excludedUserId = me.Id;
            if (preApprovalId.HasValue && preApprovalId.Value != Guid.Empty)
            {
                var quote = await EnsureAccessAsync(preApprovalId.Value, QuoteAccess.Owner);
                excludedUserId = quote.UserId;
                shares = (await _quoteShareRepository.GetByPreApprovalIdAsync(quote.Id))
                    .ToDictionary(s => s.SharedWithUserId);
            }

            if (!me.CompanyId.HasValue)
                return new List<ShareableUserDTO>();

            var term = search?.Trim();
            var coworkers = (await _userRepository.GetUsersByCompanyIdAsync(me.CompanyId.Value))
                .Where(u => u.Id != excludedUserId && IsShareable(u, me.CompanyId.Value))
                .Where(u => string.IsNullOrEmpty(term)
                    || FullName(u).Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (u.Email?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .OrderBy(FullName);

            return coworkers.Select(u =>
            {
                shares.TryGetValue(u.Id, out var share);
                return new ShareableUserDTO
                {
                    UserId = u.Id,
                    FullName = FullName(u),
                    Email = u.Email,
                    Profile = ProfileUrl(u.Profile),
                    IsShared = share != null,
                    CanEdit = share?.CanEdit ?? false
                };
            }).ToList();
        }

        public async Task<List<QuoteShareUserDTO>> GetShares(Guid preApprovalId)
        {
            var quote = await EnsureAccessAsync(preApprovalId, QuoteAccess.View);
            return await BuildShareListAsync(quote.Id);
        }

        public async Task<List<QuoteShareUserDTO>> ShareQuote(ShareQuoteRequest request)
        {
            if (request == null || request.Users == null || request.Users.Count == 0)
                throw new ValidationException("Select at least one user to share the quote with.");

            var quote = await EnsureAccessAsync(request.PreApprovalId, QuoteAccess.Owner);
            var owner = await _userRepository.GetUserById(quote.UserId)
                ?? throw new NotFoundException("Quote owner was not found.");
            if (!owner.CompanyId.HasValue)
                throw new ValidationException("You must belong to a company to share quotes.");

            // The last entry wins if the same user is sent twice.
            var requested = request.Users
                .GroupBy(u => u.UserId)
                .ToDictionary(g => g.Key, g => g.Last().CanEdit);

            var targets = await _userRepository.GetUsersByIds(requested.Keys.ToList());
            var targetsById = targets.ToDictionary(u => u.Id);

            // Validate everything before writing anything.
            foreach (var userId in requested.Keys)
            {
                if (userId == owner.Id)
                    throw new ValidationException("You cannot share a quote with its owner.");
                if (!targetsById.TryGetValue(userId, out var target))
                    throw new ValidationException($"User {userId} was not found.");
                if (!IsShareable(target, owner.CompanyId.Value))
                    throw new ValidationException($"{FullName(target)} cannot receive shared quotes. Quotes can only be shared with active loan officers in your company.");
            }

            var actorId = _loginUserDetails.UserID;
            var newlySharedWith = new List<Guid>();
            foreach (var (userId, canEdit) in requested)
            {
                var created = await _quoteShareRepository.UpsertAsync(new QuoteShareDocument
                {
                    Id = Guid.NewGuid(),
                    PreApprovalId = quote.Id,
                    OwnerUserId = quote.UserId,
                    SharedWithUserId = userId,
                    SharedByUserId = actorId,
                    CanEdit = canEdit
                });
                if (created)
                    newlySharedWith.Add(userId);
            }

            _logger.LogInformation(
                "User {UserId} shared pre-approval {PreApprovalId} with {Count} user(s) ({NewCount} new).",
                actorId, quote.Id, requested.Count, newlySharedWith.Count);

            if (newlySharedWith.Count > 0)
            {
                var actor = await _userRepository.GetUserById(actorId);
                _ = _notificationService.NotifyQuoteSharedAsync(quote, actor, newlySharedWith);
            }

            return await BuildShareListAsync(quote.Id);
        }

        public async Task<QuoteShareUserDTO> UpdatePermission(UpdateSharePermissionRequest request)
        {
            if (request == null)
                throw new ValidationException("Request cannot be empty.");

            var quote = await EnsureAccessAsync(request.PreApprovalId, QuoteAccess.Owner);
            var existing = await _quoteShareRepository.GetAsync(quote.Id, request.UserId)
                ?? throw new NotFoundException("This quote is not shared with that user.");

            existing.CanEdit = request.CanEdit;
            existing.SharedByUserId = _loginUserDetails.UserID;
            await _quoteShareRepository.UpsertAsync(existing);

            _logger.LogInformation(
                "User {UserId} set CanEdit={CanEdit} on share of pre-approval {PreApprovalId} with user {SharedWithUserId}.",
                _loginUserDetails.UserID, request.CanEdit, quote.Id, request.UserId);

            var shares = await BuildShareListAsync(quote.Id);
            return shares.First(s => s.UserId == request.UserId);
        }

        public async Task RemoveShare(RemoveQuoteShareRequest request)
        {
            if (request == null)
                throw new ValidationException("Request cannot be empty.");

            var quote = await EnsureAccessAsync(request.PreApprovalId, QuoteAccess.Owner);
            var removed = await _quoteShareRepository.DeleteAsync(quote.Id, request.UserId);
            if (!removed)
                throw new NotFoundException("This quote is not shared with that user.");

            _logger.LogInformation(
                "User {UserId} removed share of pre-approval {PreApprovalId} with user {SharedWithUserId}.",
                _loginUserDetails.UserID, quote.Id, request.UserId);
        }

        private async Task<List<QuoteShareUserDTO>> BuildShareListAsync(Guid preApprovalId)
        {
            var shares = await _quoteShareRepository.GetByPreApprovalIdAsync(preApprovalId);
            if (shares.Count == 0)
                return new List<QuoteShareUserDTO>();

            var users = (await _userRepository.GetUsersByIds(shares.Select(s => s.SharedWithUserId).ToList()))
                .ToDictionary(u => u.Id);

            return shares.Select(s =>
            {
                users.TryGetValue(s.SharedWithUserId, out var user);
                return new QuoteShareUserDTO
                {
                    UserId = s.SharedWithUserId,
                    FullName = user != null ? FullName(user) : string.Empty,
                    Email = user?.Email,
                    Profile = ProfileUrl(user?.Profile),
                    CanEdit = s.CanEdit,
                    SharedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt
                };
            }).ToList();
        }

        private async Task<UserEntity> GetCurrentUserAsync() =>
            await _userRepository.GetUserById(_loginUserDetails.UserID)
            ?? throw new NotFoundException("User was not found.");

        private static string BuildAccessDeniedMessage(QuoteAccess access, QuoteAccess required) => required switch
        {
            QuoteAccess.Owner => "Only the owner of this quote can perform this action.",
            QuoteAccess.Edit when access == QuoteAccess.View => "You have view-only access to this quote.",
            _ => "You do not have access to this quote."
        };

        private static bool IsShareable(UserEntity user, Guid companyId) =>
            user.IsActive
            && user.CompanyId == companyId
            && user.Role != UserRole.Borrower
            && user.Role != UserRole.CompanyAdmin
            && user.Role != UserRole.SuperAdmin;

        private static string FullName(UserEntity user) =>
            $"{user.FirstName} {user.LastName}".Trim();

        private static string? ProfileUrl(string? profile) =>
            string.IsNullOrEmpty(profile) ? profile : profile + "?" + IConstants.AzureToken;
    }
}
