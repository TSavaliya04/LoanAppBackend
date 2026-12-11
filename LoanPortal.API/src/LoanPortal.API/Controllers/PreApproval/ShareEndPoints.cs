using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LoanPortal.Core.Entities;
using LoanPortal.Core.Exceptions;
using LoanPortal.Core.Interfaces;
using static LoanPortal.API.Helper.ResponseHelper;

namespace LoanPortal.API.Controllers.PreApproval
{
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public class ShareEndPoints : EndpointBase
    {
        private readonly IQuoteShareService _quoteShareService;

        public ShareEndPoints(IQuoteShareService quoteShareService)
        {
            _quoteShareService = quoteShareService;
        }

        [HttpGet("preapproval/share/users")]
        public Task<IActionResult> GetShareableUsers([FromQuery] Guid? preApprovalId, [FromQuery] string? search) =>
            Run(() => _quoteShareService.GetShareableUsers(preApprovalId, search));

        [HttpGet("preapproval/share")]
        public Task<IActionResult> GetShares([FromQuery] Guid preApprovalId) =>
            Run(() => _quoteShareService.GetShares(preApprovalId));

        [HttpPost("preapproval/share")]
        public Task<IActionResult> ShareQuote([FromBody] ShareQuoteRequest request) =>
            Run(() => _quoteShareService.ShareQuote(request));

        [HttpPut("preapproval/share/permission")]
        public Task<IActionResult> UpdatePermission([FromBody] UpdateSharePermissionRequest request) =>
            Run(() => _quoteShareService.UpdatePermission(request));

        [HttpDelete("preapproval/share")]
        public Task<IActionResult> RemoveShare([FromBody] RemoveQuoteShareRequest request) =>
            Run(async () =>
            {
                await _quoteShareService.RemoveShare(request);
                return true;
            });

        private async Task<IActionResult> Run<T>(Func<Task<T>> action)
        {
            try
            {
                return Ok(SuccessResponse(await action()));
            }
            catch (ValidationException ex)
            {
                return BadRequest(ErrorResponse<T>(400, ex.Message));
            }
            catch (NotFoundException ex)
            {
                return NotFound(ErrorResponse<T>(404, ex.Message));
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(403, ErrorResponse<T>(403, ex.Message));
            }
            catch (Exception ex)
            {
                return StatusCode(500, ErrorResponse<T>(500, ex.Message));
            }
        }
    }
}
