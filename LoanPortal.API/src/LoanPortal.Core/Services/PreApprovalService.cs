using LoanPortal.Core.Entities;
using LoanPortal.Core.Exceptions;
using LoanPortal.Core.Helper;
using LoanPortal.Core.Interfaces;
using LoanPortal.Core.Repositories;
using LoanPortal.Shared.Constants;
using LoanPortal.Shared.Enum;
using MongoDB.Driver;
using System.Text;
using System.Xml.Linq;
using static MongoDB.Bson.Serialization.Serializers.SerializerHelper;
using Microsoft.Extensions.Logging;

namespace LoanPortal.Core.Services;

public class PreApprovalService : IPreApprovalService
{
    private readonly ILoginUserDetails _loginUserDetails;
    private readonly IPreApprovalRepository _preApprovalRepository;
    private readonly IUserRepository _userRepository;
    private readonly ICompanyRepository _companyRepository;
    private readonly ICountyLoanLimitRepository _countyRepository;
    private readonly IIncomeCalculationService _incomeCalculationService;
    private readonly INotificationService _notificationService;
    private readonly IQuoteShareService _quoteShareService;
    private readonly IQuoteShareRepository _quoteShareRepository;
    private readonly ILogger<PreApprovalService> _logger;

    public PreApprovalService(
        ILoginUserDetails loginUserDetails,
        IPreApprovalRepository preApprovalRepository,
        IUserRepository userRepository,
        ICompanyRepository companyRepository,
        ICountyLoanLimitRepository countyRepository,
        IIncomeCalculationService incomeCalculationService,
        INotificationService notificationService,
        IQuoteShareService quoteShareService,
        IQuoteShareRepository quoteShareRepository,
        ILogger<PreApprovalService> logger
    )
    {
        _quoteShareService = quoteShareService;
        _quoteShareRepository = quoteShareRepository;
        _loginUserDetails = loginUserDetails;
        _preApprovalRepository = preApprovalRepository;
        _userRepository = userRepository;
        _companyRepository = companyRepository;
        _countyRepository = countyRepository;
        _incomeCalculationService = incomeCalculationService;
        _notificationService = notificationService;
    }

    public async Task<PreApprovalDocument> GetPreApproval(Guid id)
    {
        var document = await _preApprovalRepository.GetByIdAsync(id);
        if (document?.Id == null || document.Id == Guid.Empty)
            throw new NotFoundException($"Pre Approval with ID {id} was not found.");

        var access = await _quoteShareService.EnsureAccessAsync(document, QuoteAccess.View);
        document.IsOwner = access == QuoteAccess.Owner;
        document.CanEdit = access >= QuoteAccess.Edit;

        // Enrich RefinanceInfo with CountyName — batch all unique IDs in parallel
        if (document.Scenarios != null)
        {
            var uniqueCountyIds = document.Scenarios
                .SelectMany(s => new[]
                {
                    s.Refinance?.RefinanceInfo?.CountyID,
                    s.Purchase?.PurchaseInfo?.CountyID
                })
                .Where(id => id.HasValue && id.Value != Guid.Empty)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            if (uniqueCountyIds.Count > 0)
            {
                var countyMap = (await Task.WhenAll(
                        uniqueCountyIds.Select(id => _countyRepository.GetByIdAsync(id))))
                    .Where(c => c != null)
                    .ToDictionary(c => c!.Id, c => c!.County);

                foreach (var scenario in document.Scenarios)
                {
                    var refinanceInfo = scenario.Refinance?.RefinanceInfo;
                    if (refinanceInfo?.CountyID != null && countyMap.TryGetValue(refinanceInfo.CountyID.Value, out var rName))
                        refinanceInfo.CountyName = rName;

                    var purchaseInfo = scenario.Purchase?.PurchaseInfo;
                    if (purchaseInfo?.CountyID != null && countyMap.TryGetValue(purchaseInfo.CountyID.Value, out var pName))
                        purchaseInfo.CountyName = pName;
                }
            }
        }

        if (!document.IsViewedByLO && document.IsOwner)
        {
            document.IsViewedByLO = true;
            _ = Task.Run(() => _preApprovalRepository.UpdateAsync(document.Id, document));
        }

        return document;
    }

    public async Task<List<TopOpportunityDTO>> GetQuoteList(int status)
    {
        try
        {
            var userId = _loginUserDetails.UserID;
            var quotes = await _preApprovalRepository.GetAllAsync(userId);
            if (status != 0)
            {
                quotes = quotes.Where(x => x.Status == status).ToList();
            }
            var results = new List<TopOpportunityDTO>();
            foreach (PreApprovalDocument quote in quotes)
            {
                List<ScenarioData> scenarios = new List<ScenarioData>();
                if (quote.Scenarios != null && quote.Scenarios.Count > 0)
                {
                    foreach (ScenarioDTO scenario in quote.Scenarios)
                    {
                        if (scenario.Purchase?.PurchaseInfo != null)
                        {
                            scenarios.Add(new ScenarioData
                            {
                                AnnualInterestRate = scenario.Purchase.PurchaseInfo.AnnualInterestRate,
                                MonthlyTotal = scenario.Purchase.LoanProgram != null ? scenario.Purchase.LoanProgram.MonthlyTotal : 0,
                                LoanAmount = scenario.Purchase.PurchaseInfo.LoanAmount,
                                LoanProgram = ((LoanProgram)scenario.Purchase.PurchaseInfo.LoanProgram).ToString() ?? "",
                                isLoanProgramFilled = scenario.LastSubmittedFormNo == (int)FormType.LoanProgram,
                                DownPaymentPercentage = scenario.Purchase.LoanProgram?.DownPaymentPercentage
                            });
                        }
                        else if (scenario.Refinance?.RefinanceInfo != null)
                        {
                            scenarios.Add(new ScenarioData
                            {
                                AnnualInterestRate = scenario.Refinance.RefinanceInfo?.InterestRate ?? 0,
                                MonthlyTotal = scenario.Refinance.LoanProgram?.MonthlyTotal ?? 0,
                                LoanAmount = scenario.Refinance.RefinanceInfo.LoanAmount,
                                LoanProgram = ((LoanProgram)(scenario.Refinance.LoanStructure?.LoanProgram ?? 0)).ToString() ?? "",
                                isLoanProgramFilled = scenario.LastSubmittedFormNo == (int)FormType.LoanProgram,
                                Cashout = scenario.Refinance.RefinanceInfo?.DesiredCashOut
                            });
                        }
                    }
                }

                results.Add(new TopOpportunityDTO
                {
                    PreApprovalId = quote.Id,
                    CreatedAt = quote.CreatedAt,
                    BorrowerName = quote.Scenarios != null
                        ? (quote.Scenarios.First().Purchase?.BorrowerInfo?.BorrowerName
                           ?? quote.Scenarios.First().Refinance?.BorrowerInfo?.BorrowerName)
                        : "",
                    LoanType = ((LoanType)(quote.LoanType)).ToString() ?? "",
                    Scenarios = scenarios
                });
            }

            return results.OrderByDescending(doc => doc.CreatedAt).ToList();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<PreApprovalReport> GetPreApprovalReport(Guid preApprovalId, Guid scenarioId)
    {
        try
        {
            PreApprovalDocument preApproval = await _quoteShareService.EnsureAccessAsync(preApprovalId, QuoteAccess.View);
            ScenarioDTO scenario = preApproval.Scenarios.FirstOrDefault(s => s.Id == scenarioId);

            UserDTO agent = UserHelper.MaptoUserDTO(await _userRepository.GetUserById(_loginUserDetails.UserID));
            
            if (agent != null && !string.IsNullOrEmpty(agent.Profile))
            {
                agent.Profile = agent.Profile + "?" + IConstants.AzureToken;
            }

            string companyName = string.Empty;
            if (agent?.CompanyId != null)
            {
                var company = await _companyRepository.GetCompanyByIdAsync(agent.CompanyId.Value);
                if (company != null) companyName = company.Name;
            }

            if (preApproval.LoanType == 1) // Refinance
            {
                var refi = scenario.Refinance;
                if (refi?.LoanProgram == null)
                    throw new ValidationException("Refinance LoanProgram cannot be null");

                decimal propertyValue = refi.RefinanceInfo?.EstimatedPropertyValue ?? 0;
                decimal loanAmount = refi.RefinanceInfo?.LoanAmount ?? 0;

                return new PreApprovalReport
                {
                    Date = DateTime.UtcNow,
                    PreApprovalId = preApproval.Id,
                    BorrowerName = refi.BorrowerInfo?.BorrowerName,
                    FirstMortgageAmount = loanAmount,
                    DownPaymentPercentage = 0,
                    DownPaymentAmount = 0,
                    PurchasePrice = propertyValue,
                    LoanProgram = refi.LoanStructure?.LoanProgram ?? 0,
                    PropertyType = 0,
                    Borrowers = new List<string>(),
                    LendingCompany = companyName,
                    OccupancyStatus = refi.RefinanceInfo?.OccupancyStatus ?? 0,
                    AgentName = refi.LenderFees?.AgentName ?? string.Empty,
                    AgentInfo = agent
                };
            }
            else // Purchase
            {
                if (scenario.Purchase?.LoanProgram == null)
                    throw new ValidationException("LoanProgram cannot be null");

                decimal purchasePrice = scenario.Purchase.LoanProgram.Price.Value;
                decimal downPercent = scenario.Purchase.PurchaseInfo.DownPayment;
                decimal downAmount = (purchasePrice * downPercent) / 100;
                decimal fma = purchasePrice - downAmount;
                List<string> borrowers = scenario.Purchase.BorrowerIncomes.Select(b => b.BorrowerName).ToList();

                return new PreApprovalReport
                {
                    Date = DateTime.UtcNow,
                    PreApprovalId = preApproval.Id,
                    BorrowerName = scenario.Purchase.BorrowerInfo.BorrowerName,
                    FirstMortgageAmount = fma,
                    DownPaymentPercentage = downPercent,    
                    DownPaymentAmount = downAmount,
                    PurchasePrice = purchasePrice,
                    LoanProgram = scenario.Purchase.LoanProgram.LoanProgram,
                    PropertyType = scenario.Purchase.PurchaseInfo.PropertyType,
                    Borrowers = borrowers,
                    LendingCompany = companyName,
                    OccupancyStatus = scenario.Purchase.PurchaseInfo.OccupancyStatus,
                    AgentName = scenario.Purchase.LenderFees.AgentName,
                    AgentInfo = agent
                };
            }
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<FHAReport> GetFHAReport(Guid preApprovalId, Guid scenarioId)
    {
        FHAReport report = new FHAReport();
        try
        {
            PreApprovalDocument preApproval = await _quoteShareService.EnsureAccessAsync(preApprovalId, QuoteAccess.View);
            ScenarioDTO scenario = preApproval.Scenarios.FirstOrDefault(s => s.Id == scenarioId);
            UserEntity user = await _userRepository.GetUserById(_loginUserDetails.UserID);

            if (preApproval.LoanType == 1) // Refinance
            {
                var refi = scenario.Refinance;
                if (refi?.LoanProgram == null)
                    throw new ValidationException("Refinance LoanProgram cannot be null");

                decimal loanAmount = refi.RefinanceInfo?.LoanAmount ?? 0;
                decimal upFrontPercent = refi.LoanProgram.UPMIPRate ?? 0;
                decimal upFrontAmount = loanAmount * (upFrontPercent / 100);
                decimal interestRate = refi.RefinanceInfo?.InterestRate ?? 0;
                int loanTerm = refi.LoanProgram.Term;
                decimal UPMIPAmount = loanAmount * (upFrontPercent / 100);
                double monthlyPI = PreApprovalHelper.CalculateMonthlyPI(loanAmount + UPMIPAmount, interestRate, loanTerm);
                decimal MMI = refi.LoanProgram.MMI ?? 0;
                decimal monthlyMortgageInsurance = ((loanAmount * MMI) / 100) / 12;

                report.Date = DateTime.UtcNow;
                report.ExpirationDate = report.Date.AddMonths(1);
                report.PreApprovalId = preApproval.Id;
                report.BorrowerName = refi.BorrowerInfo?.BorrowerName;
                report.DownPaymentAmount = 0;
                report.SalePrice = refi.RefinanceInfo?.EstimatedPropertyValue ?? 0;
                report.UpfrontMipPercent = upFrontPercent;
                report.UpfrontMipAmount = upFrontAmount;
                report.TotalLoanAmount = loanAmount;
                report.InterestRate = interestRate;
                report.LoanTerm = loanTerm;
                report.PILoanAmount = (decimal)monthlyPI;
                report.PropertyTax = refi.RefinanceInfo?.MonthlyTaxAmount ?? 0;
                report.HazardInsurancePremium = refi.RefinanceInfo?.HazardInsurance ?? 0;
                report.CoverageRate = upFrontPercent;
                report.MortgageInsurance = refi.RefinanceInfo?.MI ?? 0;
                report.LoanProgram = refi.LoanStructure?.LoanProgram ?? 0;
                report.HOADues = refi.RefinanceInfo?.AssociationFee ?? 0;
                report.TotalMonthlyPayment = report.PILoanAmount + report.PropertyTax + report.HazardInsurancePremium + report.MortgageInsurance + report.HOADues;
                // No Purchase-specific closing cost breakdown for Refi â€” use the stored value
                report.estimatedClosingCost = new EstimatedClosingCostDTO
                {
                    TotalEstSettlementCharges = refi.LoanProgram.ClosingCosts ?? 0
                };
            }
            else // Purchase
            {
                if (scenario.Purchase?.LoanProgram == null)
                    throw new ValidationException("LoanProgram cannot be null");

                decimal purchasePrice = scenario.Purchase.LoanProgram.Price.Value;
                decimal downPercent = scenario.Purchase.PurchaseInfo.DownPayment;
                decimal downAmount = (purchasePrice * downPercent) / 100;
                decimal upFront = scenario.Purchase.PurchaseInfo.MipFundingFee;
                decimal upFrontAmount = (purchasePrice * upFront) / 100;
                decimal totalLoanAmount = purchasePrice - downAmount;

                decimal interestRate = scenario.Purchase.PurchaseInfo.AnnualInterestRate;
                int loanTerm = scenario.Purchase.LoanProgram.Term;
                decimal UPMIPAmount = totalLoanAmount * (scenario.Purchase.LoanProgram.UPMIPRate.Value / 100);
                double MonthlyPILoanAmount = PreApprovalHelper.CalculateMonthlyPI(totalLoanAmount + UPMIPAmount, interestRate, loanTerm);
                decimal MMI = scenario.Purchase.LoanProgram.MMI.Value;
                decimal hazInsurancePremium = scenario.Purchase.PrepaidItems.HazardInsurance;
                decimal monthlyMortgageInsurance = ((totalLoanAmount * MMI) / 100) / 12;

                report.Date = DateTime.UtcNow;
                report.ExpirationDate = report.Date.AddMonths(1);
                report.PreApprovalId = preApproval.Id;
                report.BorrowerName = scenario.Purchase.BorrowerInfo.BorrowerName;
                report.DownPaymentAmount = downAmount;
                report.SalePrice = purchasePrice;
                report.UpfrontMipPercent = upFront;
                report.UpfrontMipAmount = upFrontAmount;
                report.TotalLoanAmount = totalLoanAmount;
                report.InterestRate = interestRate;
                report.LoanTerm = loanTerm;
                report.PILoanAmount = (decimal)MonthlyPILoanAmount;
                report.PropertyTax = scenario.Purchase.PurchaseInfo.MonthlyPropertyTax ?? 0;
                report.HazardInsurancePremium = scenario.Purchase.PurchaseInfo.HazardInsurance.Value;
                report.CoverageRate = scenario.Purchase.PurchaseInfo.MipFundingFee;
                report.MortgageInsurance = scenario.Purchase.PurchaseInfo.MiPercent.Value;
                report.LoanProgram = scenario.Purchase.PurchaseInfo.LoanProgram;
                report.HOADues = scenario.Purchase.PurchaseInfo.AssociationFee.Value;
                report.TotalMonthlyPayment = report.PILoanAmount + report.PropertyTax + report.HazardInsurancePremium + report.MortgageInsurance + report.HOADues;
                report.estimatedClosingCost = GetEstClosingCost(scenario, report);
            }

            return report;
        }             
        catch (Exception ex)
        {
            throw;
        }
    }

    private EstimatedClosingCostDTO GetEstClosingCost(ScenarioDTO scenario, FHAReport report) 
    {
        LenderFeesDTO lenderFees = scenario.Purchase.LenderFees;
        LoanProgramDTO loanProgram = scenario.Purchase.LoanProgram;
        PrepaidItemsDTO prepaidItems = scenario.Purchase.PrepaidItems;
        PurchaseInfoDTO purchaseInfo = scenario.Purchase.PurchaseInfo;
        MiscFeesDTO miscFees = scenario.Purchase.MiscFees;

        EstimatedClosingCostDTO estClosingCost = new EstimatedClosingCostDTO();
        
        estClosingCost.DiscountFeePercent = lenderFees.DiscountFeePercentage;
        estClosingCost.DiscountFee = lenderFees.DiscountFee;
        estClosingCost.OriginationFeePercent = lenderFees.LoanOriginationFeePercentage;
        estClosingCost.OriginationFee = lenderFees.LoanOriginationFee;
        estClosingCost.AppraisalFee = lenderFees.AppraisalFee;
        estClosingCost.PrepaidInterestDays = prepaidItems.PrepaidInterestDays;
        estClosingCost.PrepaidInterest = prepaidItems.PrepaidInterestAmount;
        estClosingCost.HazInsPremium = prepaidItems.HazardInsurance;
        estClosingCost.HazInsReserveMonths = prepaidItems.HazardInsuranceMonths;
        estClosingCost.HazInsReserve = prepaidItems.HazardInsuranceReserves;
        estClosingCost.PpdPropTaxesMonths = prepaidItems.PropertyTaxMonths;
        estClosingCost.PpdPropTaxes = prepaidItems.PropertyTaxAmount;
        estClosingCost.EscrowFees = lenderFees.EscrowFees;
        estClosingCost.TitleInsurance = lenderFees.TitleFees.Value;
        estClosingCost.ThirdPartyLenderFee = lenderFees.ThirdPartyLenderFee.Value;
        estClosingCost.EarnestMoneyDeposit = miscFees.EarnestMoneyDeposit;
        estClosingCost.LenderCredit = miscFees.LenderCredit;
        estClosingCost.SellerCredit = miscFees.SellerCredit;
        estClosingCost.MiscFee4 = estClosingCost.MiscFee4;
       
        estClosingCost.TotalEstSettlementCharges = new[]
        {
            estClosingCost.DiscountFee,
            estClosingCost.OriginationFee,
            estClosingCost.AppraisalFee,
            estClosingCost.PrepaidInterest,
            estClosingCost.HazInsPremium,
            estClosingCost.HazInsReserve,
            estClosingCost.PpdPropTaxes,
            estClosingCost.EscrowFees,
            estClosingCost.TitleInsurance,
            estClosingCost.ThirdPartyLenderFee
        }.Sum();

        decimal miscFeesSum = (decimal)new[]
        {
            estClosingCost.MiscFee4,
            estClosingCost.EarnestMoneyDeposit,
            estClosingCost.SellerCredit,
            estClosingCost.LenderCredit
        }.Sum();

        estClosingCost.DownPayment = report.DownPaymentAmount;
        estClosingCost.TotalEstFundToClose = (estClosingCost.TotalEstSettlementCharges + report.DownPaymentAmount) - (miscFeesSum);
        return estClosingCost;
    }

    public async Task<QuickQuote> GetQuickQuote(Guid preApprovalId, Guid scenarioId)
    {
        PreApprovalDocument preApproval = await _quoteShareService.EnsureAccessAsync(preApprovalId, QuoteAccess.View);
        ScenarioDTO scenario = preApproval.Scenarios.FirstOrDefault(s => s.Id == scenarioId);

        QuickQuote quote = new QuickQuote();

        if (preApproval.LoanType == 1) // Refinance
        {
            var refi = scenario.Refinance;
            if (refi?.LoanProgram == null)
                throw new ValidationException("Refinance LoanProgram cannot be null");

            quote.HomeValue = refi.RefinanceInfo?.EstimatedPropertyValue ?? 0;
            quote.InterestRate = refi.RefinanceInfo?.InterestRate ?? 0;
            quote.DownPaymentPercent = 0;
            quote.DownPayment = 0;
            quote.LoanProgram = refi.LoanStructure?.LoanProgram ?? 0;

            decimal loanAmount = refi.RefinanceInfo?.LoanAmount ?? 0;
            decimal upmipAmount = loanAmount * ((refi.LoanProgram.UPMIPRate ?? 0) / 100);
            double monthlyPI = PreApprovalHelper.CalculateMonthlyPI(loanAmount + upmipAmount, quote.InterestRate, refi.LoanProgram.Term);
            quote.PrincipalAndInterest = (decimal)monthlyPI;

            quote.PropertyTax = refi.RefinanceInfo?.MonthlyTaxAmount ?? 0;
            quote.HazardInsurance = refi.RefinanceInfo?.HazardInsurance ?? 0;
            quote.MortgageInsurance = refi.RefinanceInfo?.MI ?? 0;
            quote.HoaFee = refi.RefinanceInfo?.AssociationFee ?? 0;
            quote.MonthlyTotal = (decimal)(quote.PrincipalAndInterest + quote.PropertyTax + quote.HazardInsurance + quote.MortgageInsurance + quote.HoaFee);

            quote.ClosingCosts = refi.LoanProgram.ClosingCosts ?? 0;
            quote.SellerCredit = 0;
            quote.LenderCredit = 0;
            quote.EarnestMoneyDeposit = 0;
            quote.MiscFee4 = 0;
            quote.TotalRequired = quote.ClosingCosts;
        }
        else // Purchase
        {
            if (scenario.Purchase?.LoanProgram == null)
                throw new ValidationException("LoanProgram cannot be null");

            quote.HomeValue = scenario.Purchase.LoanProgram.Price.Value;
            quote.InterestRate = scenario.Purchase.LoanProgram.InterestRate;
            decimal downPercent = scenario.Purchase.PurchaseInfo.DownPayment;
            quote.DownPaymentPercent = downPercent;
            quote.LoanProgram = scenario.Purchase.PurchaseInfo.LoanProgram;

            decimal purchasePrice = scenario.Purchase.LoanProgram.Price.Value;
            decimal downAmount = (purchasePrice * downPercent) / 100;
            decimal totalLoanAmount = purchasePrice - downAmount;
            decimal UPMIPAmount = totalLoanAmount * (scenario.Purchase.LoanProgram.UPMIPRate.Value / 100);
            double monthlyPI = PreApprovalHelper.CalculateMonthlyPI(totalLoanAmount + UPMIPAmount, quote.InterestRate, scenario.Purchase.LoanProgram.Term);
            quote.PrincipalAndInterest = (decimal)monthlyPI;

            quote.PropertyTax = scenario.Purchase.PurchaseInfo.MonthlyPropertyTax ?? 0;
            quote.HazardInsurance = scenario.Purchase.PurchaseInfo.HazardInsurance.Value;
            quote.MortgageInsurance = scenario.Purchase.PurchaseInfo.MiPercent.Value;
            quote.HoaFee = scenario.Purchase.PurchaseInfo.AssociationFee.Value;
            quote.MonthlyTotal = (decimal)(quote.PrincipalAndInterest + quote.PropertyTax + quote.HazardInsurance + quote.MortgageInsurance + quote.HoaFee);

            quote.ClosingCosts = (GetEstClosingCost(scenario, new FHAReport())).TotalEstSettlementCharges;
            quote.DownPayment = downAmount;

            MiscFeesDTO miscFees = scenario.Purchase.MiscFees;
            quote.SellerCredit = miscFees.SellerCredit.Value;
            quote.LenderCredit = miscFees.LenderCredit.Value;
            quote.EarnestMoneyDeposit = miscFees.EarnestMoneyDeposit.Value;
            quote.MiscFee4 = miscFees.MiscFee4.Value;
            decimal miscFeesSum = (quote.SellerCredit + quote.LenderCredit + quote.EarnestMoneyDeposit + quote.MiscFee4);
            quote.TotalRequired = (quote.DownPayment + quote.ClosingCosts) - miscFeesSum;
        }

        return quote;
    }

    public async Task ClonePreApproval(Guid preApprovalId)
    {
        try
        {
            PreApprovalDocument preApproval = await _quoteShareService.EnsureAccessAsync(preApprovalId, QuoteAccess.Owner);

            PreApprovalDocument clonedPreApproval = preApproval;
            clonedPreApproval.Id = Guid.NewGuid();
            clonedPreApproval.CreatedAt = DateTime.UtcNow;
            await _preApprovalRepository.InsertAsync(clonedPreApproval);
            // Track last activity
            await _userRepository.UpdateUserLastActivityAsync(_loginUserDetails.UserID, DateTime.UtcNow);
        }
        catch (Exception ex) { 
        }
    }

    public Task<PreApprovalDocument> SavePreApproval(PreApprovalDTO preApproval)
    {
        return SavePreApprovalInternal(preApproval, notifyQuoteCreated: true);
    }

    public Task<PreApprovalDocument> SaveImportedPreApproval(PreApprovalDTO preApproval)
    {
        return SavePreApprovalInternal(preApproval, notifyQuoteCreated: false);
    }

    private async Task<PreApprovalDocument> SavePreApprovalInternal(PreApprovalDTO preApproval, bool notifyQuoteCreated)
    {
        try
        {
            var preApprovalDocument = new PreApprovalDocument
            {
                Id = preApproval.Id ?? Guid.NewGuid(),
                CreatedAt = preApproval.CreatedAt ?? DateTime.UtcNow,
                UpdatedAt = preApproval.UpdatedAt ?? DateTime.UtcNow,
                LastSubmittedFormNo = preApproval.LastSubmittedFormNo ?? 0,
                LastSubmittedScenarioNo = preApproval.LastSubmittedScenarioNo ?? 0,
                LoanType = preApproval.LoanType,
                Status = preApproval.Status,
                StatusUpdatedAt = preApproval.StatusUpdatedAt,
                Scenarios = preApproval.Scenarios,
                UpdatedBy = _loginUserDetails.UserID
            };

            if (preApproval.Id.HasValue && preApproval.Id != Guid.Empty)
            {
                var existing = await _preApprovalRepository.GetByIdAsync(preApproval.Id.Value);
                if (existing != null)
                {
                    await _quoteShareService.EnsureAccessAsync(existing, QuoteAccess.Edit);
                    preApprovalDocument.UserId = existing.UserId;
                    preApprovalDocument.CreatedAt = existing.CreatedAt;
                }
                else
                {
                    preApprovalDocument.UserId = _loginUserDetails.UserID;
                }
                await _preApprovalRepository.UpdateAsync(preApprovalDocument.Id, preApprovalDocument);

                // Notify company-mates that a quote was updated
                var actorForUpdate = await _userRepository.GetUserById(_loginUserDetails.UserID);
                var savedDocForUpdate = await _preApprovalRepository.GetByIdAsync(preApprovalDocument.Id);
                _ = _notificationService.NotifyQuoteUpdatedAsync(savedDocForUpdate, actorForUpdate);
            }
            else
            {
                preApprovalDocument.UserId = _loginUserDetails.UserID;
                await _preApprovalRepository.InsertAsync(preApprovalDocument);

                if (notifyQuoteCreated)
                {
                    // Notify the creator that their new quote was created.
                    var actorForCreate = await _userRepository.GetUserById(_loginUserDetails.UserID);
                    var savedDocForCreate = await _preApprovalRepository.GetByIdAsync(preApprovalDocument.Id);
                    _ = _notificationService.NotifyQuoteCreatedAsync(savedDocForCreate, actorForCreate);
                }
            }

            // Track last activity
            await _userRepository.UpdateUserLastActivityAsync(_loginUserDetails.UserID, DateTime.UtcNow);

            return await _preApprovalRepository.GetByIdAsync(preApprovalDocument.Id);
        }
        catch (Exception e) 
        {
            throw;
        }
    }

    public async Task DeletePreApproval(List<Guid> preApprovalIds)
    {
        try
        {
            if (preApprovalIds == null || !preApprovalIds.Any())
                throw new ValidationException("PreApproval IDs cannot be null or empty");

            preApprovalIds = preApprovalIds.Distinct().ToList();
            foreach (var id in preApprovalIds)
            {
                var quote = await _preApprovalRepository.GetByIdAsync(id);
                if (quote != null && quote.Id != Guid.Empty)
                    await _quoteShareService.EnsureAccessAsync(quote, QuoteAccess.Owner);
            }

            await _preApprovalRepository.DeleteManyAsync(preApprovalIds);
            await _quoteShareRepository.DeleteByPreApprovalIdsAsync(preApprovalIds);

            // Cascade: delete all income calculator data linked to these PreApprovals
            foreach (var id in preApprovalIds)
                await _incomeCalculationService.DeleteByPreApprovalId(id);
        }
        catch (Exception e)
        {
            throw;
        }
    }

    public async Task<PreApprovalDocument> UpdateApplicationStatus(Guid id, int status)
    {
        try
        {
            var preApprovalDoc = await _quoteShareService.EnsureAccessAsync(id, QuoteAccess.Edit);
            var oldStatus = preApprovalDoc.Status; // capture before overwriting
            preApprovalDoc.Status = status;
            preApprovalDoc.StatusUpdatedAt = DateTime.Now;

            await _preApprovalRepository.UpdateAsync(id, preApprovalDoc);

            // Notify company-mates of the status change
            var actor = await _userRepository.GetUserById(_loginUserDetails.UserID);
            _ = _notificationService.NotifyQuoteStatusChangedAsync(preApprovalDoc, actor, oldStatus, status);

            // Track last activity
            await _userRepository.UpdateUserLastActivityAsync(_loginUserDetails.UserID, DateTime.UtcNow);

            return preApprovalDoc;
        }
        catch(Exception e)
        {
            throw;
        }
    }

    public async Task<DashboardDTO> GetDashboardData()
    {
        try
        {
            var userId = _loginUserDetails.UserID;
            var user = await _userRepository.GetUserById(userId);
            Guid? teamId = user?.TeamId;
            Guid? queryTeamId = teamId.HasValue ? teamId : null;
            Guid? queryUserId = teamId.HasValue ? null : userId;
            
            // Calculate weekly metrics
            var today = DateTime.UtcNow.Date;
            var startOfWeek = today.AddDays(-(int)today.DayOfWeek); // Sunday
            var endOfWeek = startOfWeek.AddDays(7);
            var startOfLastWeek = startOfWeek.AddDays(-7);
            var endOfLastWeek = startOfWeek;

            // Get quotes created this week (based on CreatedAt)
            var thisWeekPreApprovals = await _preApprovalRepository.GetByDateRange(null, userId, startOfWeek, endOfWeek);
            var quotesCreatedThisWeek = thisWeekPreApprovals.Count;

            // Get quotes created last week (based on CreatedAt)
            var lastWeekPreApprovals = await _preApprovalRepository.GetByDateRange(null, userId, startOfLastWeek, endOfLastWeek);
            var quotesCreatedLastWeek = lastWeekPreApprovals.Count;

            // Get pre-approvals that were pre-approved this week (based on PreApprovedAt)
            var thisWeekPreApproved = await _preApprovalRepository.GetByPreApprovedDateRange(null, userId, startOfWeek, endOfWeek);
            var preApprovedThisWeek = thisWeekPreApproved.Count;

            // Get pre-approvals that were pre-approved last week (based on PreApprovedAt)
            var lastWeekPreApproved = await _preApprovalRepository.GetByPreApprovedDateRange(null, userId, startOfLastWeek, endOfLastWeek);
            var preApprovedLastWeek = lastWeekPreApproved.Count;

            // Calculate changes
            var quotesCreatedChange = quotesCreatedThisWeek - quotesCreatedLastWeek;
            var preApprovedChange = preApprovedThisWeek - preApprovedLastWeek;

            return new DashboardDTO
            {
                QuotesCreatedThisWeek = quotesCreatedThisWeek,
                QuotesCreatedLastWeek = quotesCreatedLastWeek,
                QuotesCreatedChange = quotesCreatedChange,
                PreApprovedThisWeek = preApprovedThisWeek,
                PreApprovedLastWeek = preApprovedLastWeek,
                PreApprovedChange = preApprovedChange
            };
        }
        catch (Exception e)
        {
            throw;
        }
    }

    public async Task<PagedContinueWorkingQuotesDTO> GetContinueWorkingQuotes(GetContinueWorkingRequest request)
    {
        var userId = _loginUserDetails.UserID;
        request ??= new GetContinueWorkingRequest();

        var sharedWithMe = request.Scope == QuoteListScope.Mine
            ? new Dictionary<Guid, QuoteShareDocument>()
            : (await _quoteShareRepository.GetBySharedWithUserAsync(userId)).ToDictionary(s => s.PreApprovalId);

        var (quotes, totalCount) = await _preApprovalRepository.GetRecentQuotesAsync(userId, sharedWithMe.Keys.ToList(), request);

        var shareCounts = await _quoteShareRepository.GetShareCountsAsync(quotes.Select(q => q.Id));

        // Collect all unique user IDs needed across all quotes, then batch-fetch in one DB call
        var userIdsToFetch = new HashSet<Guid>(quotes.Select(q => q.UserId));
        foreach (var q in quotes)
            if (q.UpdatedBy.HasValue) userIdsToFetch.Add(q.UpdatedBy.Value);
        foreach (var share in sharedWithMe.Values)
            userIdsToFetch.Add(share.SharedByUserId);
        var usersMap = (await _userRepository.GetUsersByIds(userIdsToFetch.ToList()))
            .ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());

        var result = new List<ContinueWorkingQuoteDTO>();
        foreach (var quote in quotes)
        {
            var latestScenario = quote.Scenarios?
                .OrderByDescending(s => s.CreatedAt ?? DateTime.MinValue)
                .FirstOrDefault();

            string borrowerName = "";

            if (quote.LoanType == 1) // Refinance
            {
                borrowerName = latestScenario?.Refinance?.BorrowerInfo?.BorrowerName ?? "";
            }
            else // Purchase
            {
                borrowerName = latestScenario?.Purchase?.BorrowerInfo?.BorrowerName ?? "";
            }

            var loanTypeStr = quote.LoanType == 1 ? "Refinance" : "Purchase";
            string loanProgramStr = "";

            if (quote.Scenarios != null && quote.Scenarios.Any())
            {
                var loanPrograms = quote.Scenarios.Select(s => 
                {
                    int? val = quote.LoanType == 1 
                        ? s.Refinance?.LoanStructure?.LoanProgram 
                        : s.Purchase?.LoanProgram?.LoanProgram;
                    
                    return val.HasValue && Enum.IsDefined(typeof(LoanProgram), val.Value)
                        ? ((LoanProgram)val.Value).ToString()
                        : string.Empty;
                })
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();

                loanProgramStr = string.Join(", ", loanPrograms);
            }

            usersMap.TryGetValue(quote.UserId, out var ownerName);

            string updatedByName = null;
            if (quote.UpdatedBy.HasValue)
                usersMap.TryGetValue(quote.UpdatedBy.Value, out updatedByName);

            var isOwner = quote.UserId == userId;
            sharedWithMe.TryGetValue(quote.Id, out var myShare);
            string? sharedByName = null;
            if (!isOwner && myShare != null)
                usersMap.TryGetValue(myShare.SharedByUserId, out sharedByName);

            result.Add(new ContinueWorkingQuoteDTO
            {
                PreApprovalId = quote.Id,
                BorrowerName = borrowerName,
                LoanType = loanTypeStr,
                LoanProgram = loanProgramStr,
                OwnerName = ownerName ?? "",
                UpdatedAt = quote.UpdatedAt,
                UpdatedBy = updatedByName,
                TotalScenarios = quote.Scenarios?.Count ?? 0,
                IsCreatedByBorrower = quote.IsCreatedByBorrower,
                IsViewedByLO = quote.IsViewedByLO,
                IsOwner = isOwner,
                CanEdit = isOwner || (myShare?.CanEdit ?? false),
                SharedWithCount = shareCounts.TryGetValue(quote.Id, out var count) ? count : 0,
                SharedByName = sharedByName
            });
        }

        return new PagedContinueWorkingQuotesDTO
        {
            Items = result,
            TotalCount = totalCount,
            PageNumber = request.PageNumber,
            PageSize = request.PageSize
        };
    }


    public async Task<CreateLoanFileResponse> CreateLoanFile(Guid preApprovalId, Guid scenarioId)
    {
        var preApproval = await GetPreApproval(preApprovalId);

        var scenario = preApproval.Scenarios?.FirstOrDefault(s => s.Id == scenarioId)
            ?? throw new NotFoundException($"Scenario with ID {scenarioId} not found on this PreApproval.");

        // Stamp the first-ever MISMO download on this scenario.
        // Re-downloads are intentionally skipped to keep counts unique per scenario.
        if (scenario.MismoDownloadedAt == null)
        {
            scenario.MismoDownloadedAt = DateTime.UtcNow;
            await _preApprovalRepository.UpdateAsync(preApproval.Id, preApproval);
        }

        bool isPurchase = preApproval.LoanType == (int)LoanType.Purchase;

        int     loanProgramInt; decimal baseLoanAmount, interestRate, backEndRatio, frontEndRatio;
        int     termYears;      decimal propertyValue;
        int     occupancyStatus, propertyType;
        string  borrowerName, borrowerEmail, borrowerPhone, coBorrowerName, coBorrowerPhone;
        DateTime? borrowerDob = null; MaritalStatus? borrowerMaritalStatus = null;
        string  borrowerSsn = "", borrowerAddress = "";
        List<BorrowerIncomeDTO> borrowerIncomes;
        List<DebtBreakdownDTO>  allDebts = new();

        if (isPurchase)
        {
            var p  = scenario.Purchase   ?? throw new NotFoundException("Purchase data missing.");
            var lp = p.LoanProgram       ?? throw new NotFoundException("LoanProgram missing.");
            var pi = p.PurchaseInfo      ?? throw new NotFoundException("PurchaseInfo missing.");
            var bi = p.BorrowerInfo;
            loanProgramInt  = lp.LoanProgram;   baseLoanAmount = lp.BaseLoanAmount;
            interestRate    = lp.InterestRate;  backEndRatio   = lp.BackEndRatio  ?? 0;
            frontEndRatio   = lp.FrontEndRatio ?? 0;  termYears = lp.Term;
            propertyValue   = pi.PurchasePrice; occupancyStatus = pi.OccupancyStatus;
            propertyType    = pi.PropertyType;
            borrowerName    = bi?.BorrowerName        ?? "";
            borrowerEmail   = bi?.BorrowerEmail       ?? "";
            borrowerPhone   = bi?.BorrowerCellNumber  ?? "";
            coBorrowerName  = bi?.CoBorrowerName      ?? "";
            coBorrowerPhone = bi?.CoBorrowerCellNumber ?? "";
            borrowerDob     = bi?.DateOfBirth;
            borrowerMaritalStatus = bi?.MaritalStatus;
            borrowerSsn     = bi?.Ssn ?? "";
            borrowerAddress = bi?.CurrentAddress ?? "";
            borrowerIncomes = p.BorrowerIncomes ?? new();
            foreach (var b in borrowerIncomes) allDebts.AddRange(b.Debts ?? new());
        }
        else
        {
            var r  = scenario.Refinance  ?? throw new NotFoundException("Refinance data missing.");
            var lp = r.LoanProgram       ?? throw new NotFoundException("Refinance LoanProgram missing.");
            var ri = r.RefinanceInfo     ?? throw new NotFoundException("RefinanceInfo missing.");
            var bi = r.BorrowerInfo;
            loanProgramInt  = r.LoanStructure?.LoanProgram ?? lp.LoanProgram;
            baseLoanAmount  = lp.BaseLoanAmount;  interestRate  = lp.InterestRate;
            backEndRatio    = lp.BackEndRatio  ?? 0; frontEndRatio = lp.FrontEndRatio ?? 0;
            termYears       = lp.Term;
            propertyValue   = ri.EstimatedPropertyValue; occupancyStatus = ri.OccupancyStatus;
            propertyType    = 1;
            borrowerName    = bi?.BorrowerName        ?? "";
            borrowerEmail   = bi?.BorrowerEmail       ?? "";
            borrowerPhone   = bi?.BorrowerCellNumber  ?? "";
            coBorrowerName  = bi?.CoBorrowerName      ?? "";
            coBorrowerPhone = bi?.CoBorrowerCellNumber ?? "";
            borrowerDob     = bi?.DateOfBirth;
            borrowerMaritalStatus = bi?.MaritalStatus;
            borrowerSsn     = bi?.Ssn ?? "";
            borrowerAddress = bi?.CurrentAddress ?? "";
            borrowerIncomes = new();
            foreach (var b in r.BorrowerIncomes ?? new())
                allDebts.AddRange(b.Debts?.Select(d => new DebtBreakdownDTO
                    { DebtType = d.DebtType, Balance = d.Balance, MonthlyPayment = d.MonthlyPayment })
                    ?? Enumerable.Empty<DebtBreakdownDTO>());
        }

        int    borrowerCount  = isPurchase ? Math.Max(borrowerIncomes.Count, 1) : 1;
        string mortgageType   = PreApprovalHelper.MapMortgageType(loanProgramInt);
        int    periodCount    = termYears * 12;
        string loanPurpose    = isPurchase ? "Purchase" : "Refinance";
        string intentToOccupy = occupancyStatus == (int)OccupancyStatus.OwnerOccupied ? "Yes" : "No";
        string productDesc    = $"{mortgageType} {termYears}-Year Fixed";



        var parties = new List<XElement>();
        decimal? primaryIncome = borrowerIncomes.Count > 0 ? borrowerIncomes[0].MonthlyIncome : null;
        parties.Add(PreApprovalHelper.BuildParty(1, borrowerName, borrowerEmail, borrowerPhone,
                               primaryIncome, intentToOccupy, borrowerDob, borrowerMaritalStatus, borrowerSsn, borrowerAddress));

        if (!string.IsNullOrWhiteSpace(coBorrowerName))
        {
            decimal? coIncome = borrowerIncomes.Count > 1 ? borrowerIncomes[1].MonthlyIncome : null;
            string coPhone   = !string.IsNullOrWhiteSpace(coBorrowerPhone) ? coBorrowerPhone : borrowerPhone;
            string coAddress = !string.IsNullOrWhiteSpace(borrowerAddress)  ? borrowerAddress  : "";
            parties.Add(PreApprovalHelper.BuildParty(2, coBorrowerName, "", coPhone, coIncome, intentToOccupy, null, null, "", coAddress));
        }

        var liabilities = PreApprovalHelper.BuildLiabilities(allDebts);

        var xml = PreApprovalHelper.BuildMismoXmlString(
            preApproval,
            loanPurpose,
            borrowerCount,
            baseLoanAmount,
            interestRate,
            periodCount,
            mortgageType,
            backEndRatio,
            frontEndRatio,
            productDesc,
            propertyType,
            propertyValue,
            occupancyStatus,
            parties,
            liabilities);

        return new CreateLoanFileResponse
        {
            PreApprovalId = preApprovalId,
            ScenarioId = scenarioId,
            XmlData = xml
        };
    }

}
