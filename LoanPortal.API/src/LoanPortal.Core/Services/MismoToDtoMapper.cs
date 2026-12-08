using System.Globalization;
using System.Xml.Linq;
using LoanPortal.Core.Entities;
using LoanPortal.Core.Exceptions;
using LoanPortal.Core.Repositories;
using LoanPortal.Shared.Enum;

namespace LoanPortal.Core.Services;

/// <summary>Maps ARIVE's MISMO 3.4 values into the portal's quote DTO shape.</summary>
public class MismoToDtoMapper
{
    private readonly ICountyLoanLimitRepository _countyRepository;

    public MismoToDtoMapper(ICountyLoanLimitRepository countyRepository)
    {
        _countyRepository = countyRepository;
    }

    public async Task<PreApprovalDTO> MapAsync(AriveXmlPayload payload, Guid userId)
    {
        var document = payload.Document;
        var ns = payload.Namespace;
        var message = document.Descendants(ns + "MESSAGE").First();
        // Read loan-level data from the subject loan only. ARIVE also nests TERMS_OF_LOAN inside existing-mortgage
        // liabilities and PROPERTY_DETAIL inside owned-property assets, and those can come first in the document.
        var loanScope = FindSubjectLoan(message, ns) ?? message;
        var isRefinance = IsRefinance(loanScope, ns);
        var now = DateTime.UtcNow;

        var parties = message.Descendants(ns + "PARTY").ToList();
        var primaryParty = FindParty(parties, ns, "Borrower", "Primary");
        var secondaryParty = FindParty(parties, ns, "Borrower", "Secondary");
        var loanOriginator = FindParty(parties, ns, "LoanOriginator", null);
        var terms = loanScope.Descendants(ns + "TERMS_OF_LOAN").FirstOrDefault(element => element.Descendants(ns + "BaseLoanAmount").Any())
            ?? message.Descendants(ns + "TERMS_OF_LOAN").FirstOrDefault(element =>
                element.Descendants(ns + "BaseLoanAmount").Any() && !element.Ancestors(ns + "LIABILITY").Any())
            ?? throw new XmlParseException("Missing required MISMO element: <TERMS_OF_LOAN>/<BaseLoanAmount>.");
        var subjectProperty = message.Descendants(ns + "SUBJECT_PROPERTY").FirstOrDefault();
        var property = subjectProperty?.Descendants(ns + "PROPERTY_DETAIL").FirstOrDefault();
        var subjectAddress = subjectProperty?.Descendants(ns + "ADDRESS").FirstOrDefault();
        var expenses = loanScope.Descendants(ns + "HOUSING_EXPENSE").ToList();
        var liabilities = message.Descendants(ns + "LIABILITY").ToList();

        var loanAmount = ParseDecimal(terms, ns, "BaseLoanAmount") ?? 0m;
        var interestRate = ParseDecimal(terms, ns, "NoteRatePercent") ?? 0m;
        var loanProgram = MapLoanProgram(GetText(terms, ns, "MortgageType"));
        var term = MapTermYears(loanScope.Descendants(ns + "AMORTIZATION_RULE").FirstOrDefault(), ns);
        var (countyId, countyName) = await FindCountyAsync(GetText(subjectAddress, ns, "CountyName"));
        var propertyType = MapPropertyType(property, ns);
        var occupancy = MapOccupancy(property, ns);
        var hazardInsurance = GetHousingExpense(expenses, ns, "HomeownersInsurance");
        var associationFee = GetHousingExpense(expenses, ns, "HomeownersAssociationDuesAndFees");
        var realEstateTax = GetHousingExpense(expenses, ns, "RealEstateTax");
        var mortgageInsurance = GetHousingExpense(expenses, ns, "MIPremium");

        var scenario = new ScenarioDTO
        {
            Id = Guid.NewGuid(),
            ScenarioOrder = 1,
            ScenarioName = "Imported from XML",
            CreatedAt = now,
            UpdatedAt = now,
            LastSubmittedFormNo = 0
        };

        if (isRefinance)
        {
            scenario.Refinance = MapRefinance(
                loanScope, ns, now, primaryParty, secondaryParty, loanOriginator, parties, liabilities,
                property, terms, loanAmount, interestRate, loanProgram, term, countyName, countyId,
                propertyType, occupancy, realEstateTax, hazardInsurance, associationFee, mortgageInsurance);
        }
        else
        {
            scenario.Purchase = MapPurchase(
                message, ns, now, primaryParty, secondaryParty, loanOriginator, parties, liabilities,
                property, loanAmount, interestRate, loanProgram, term, countyName, countyId, propertyType,
                occupancy, realEstateTax, hazardInsurance, associationFee, mortgageInsurance);
        }

        return new PreApprovalDTO
        {
            UserId = userId,
            LoanType = (int)(isRefinance ? LoanType.Refinance : LoanType.Purchase),
            Status = (int)ApplicationStatus.TBD,
            LastSubmittedFormNo = 1,
            LastSubmittedScenarioNo = 1,
            CreatedAt = now,
            UpdatedAt = now,
            IsCreatedByBorrower = false,
            IsViewedByLO = true,
            Scenarios = new List<ScenarioDTO> { scenario }
        };
    }

    private static XElement? FindSubjectLoan(XElement message, XNamespace ns)
    {
        var loans = message.Descendants(ns + "LOAN").ToList();
        return loans.FirstOrDefault(loan =>
                EqualsIgnoreCase((string?)loan.Attribute("LoanRoleType") ?? GetText(loan, ns, "LoanRoleType"), "SubjectLoan"))
            ?? (loans.Count == 1 ? loans[0] : null);
    }

    /// <param name="scope">The subject LOAN element (or the whole MESSAGE when no subject loan can be identified).</param>
    private static bool IsRefinance(XElement scope, XNamespace ns)
    {
        var purpose = scope.Descendants(ns + "LoanPurposeType")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);

        if (purpose is not null)
        {
            if (EqualsIgnoreCase(purpose, "Purchase"))
                return false;
            // MISMO 3.x uses "Refinance"; older/vendor variants include "CashOutRefinance", "NoCashOutRefinance".
            if (purpose.Contains("Refinance", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // No usable LoanPurposeType: only treat as refinance when a REFINANCE block actually carries data.
        return scope.Descendants(ns + "REFINANCE").Any(element => !string.IsNullOrWhiteSpace(element.Value));
    }

    /// <summary>
    /// Matches the MISMO county against the portal's county list. ARIVE sends "Los Angeles County" while the
    /// portal stores "Los Angeles", so retry without the suffix. Returns the portal's stored name when matched.
    /// </summary>
    private async Task<(Guid? Id, string? Name)> FindCountyAsync(string? countyName)
    {
        if (string.IsNullOrWhiteSpace(countyName))
            return (null, null);

        var county = await _countyRepository.FindByNameAsync(countyName);
        if (county is null)
        {
            var trimmed = System.Text.RegularExpressions.Regex.Replace(
                countyName.Trim(), @"\s+(County|Parish|Borough)$", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!string.Equals(trimmed, countyName.Trim(), StringComparison.OrdinalIgnoreCase))
                county = await _countyRepository.FindByNameAsync(trimmed);
        }

        return county is null ? (null, countyName) : (county.Id, county.County);
    }

    /// <summary>The portal stores the loan term in years; MISMO gives the amortization period (usually months).</summary>
    private static int MapTermYears(XElement? amortizationRule, XNamespace ns)
    {
        var count = ParseInt(amortizationRule, ns, "LoanAmortizationPeriodCount");
        if (count <= 0)
            return DefaultTermYears;

        var periodType = GetText(amortizationRule, ns, "LoanAmortizationPeriodType");
        var years = EqualsIgnoreCase(periodType, "Year") ? count : count / 12;
        return years > 0 ? years : DefaultTermYears;
    }

    // Defaults the portal applies to a new quote (LoanPortal.Mobile pre-approval form defaults).
    // ARIVE's MISMO export does not itemize these, so imported quotes get the same starting values.
    private const int DefaultTermYears = 30;
    private const decimal DefaultAppraisalFee = 800m;
    private const decimal DefaultEscrowFees = 3000m;
    private const decimal DefaultTitleFees = 3000m;
    private const decimal DefaultThirdPartyLenderFee = 2495m;
    private const int DefaultHazardInsuranceMonths = 6;
    private const int DefaultPropertyTaxMonths = 6;
    private const decimal DefaultRentalPercentage = 75m;
    private const decimal DefaultMonthlyPropertyTaxPercentage = 1.25m;

    // Portal's "Cash Out or Rate & Term" values (RefinanceInfoForm): "1" = Rate and Term, "2" = Cash Out.
    private const int RefinanceTypeRateAndTerm = 1;
    private const int RefinanceTypeCashOut = 2;

    /// <summary>
    /// MISMO RefinanceCashOutDeterminationType: CashOut, LimitedCashOut, NoCashOut, Unknown.
    /// LimitedCashOut is how agencies classify a rate-and-term refinance.
    /// </summary>
    private static int MapRefinanceType(string? determination, decimal? cashOutAmount) => determination?.ToLowerInvariant() switch
    {
        "cashout" => RefinanceTypeCashOut,
        "nocashout" or "limitedcashout" => RefinanceTypeRateAndTerm,
        _ => cashOutAmount > 0m ? RefinanceTypeCashOut : RefinanceTypeRateAndTerm
    };

    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    /// <summary>
    /// Liabilities secured by the subject property. ARIVE links them through RELATIONSHIP elements from the
    /// owned-property ASSET flagged OwnedPropertySubjectIndicator=true to its LIABILITY. When those links are
    /// absent, fall back to mortgages marked for payoff, then to every liability.
    /// </summary>
    private static List<XElement> SubjectPropertyLiens(List<XElement> liabilities, XNamespace ns)
    {
        var deal = liabilities.FirstOrDefault()?.Ancestors(ns + "DEAL").FirstOrDefault();
        if (deal is null)
            return liabilities;

        var subjectAssetLabels = deal.Descendants(ns + "ASSET")
            .Where(asset => ParseBoolean(GetText(asset, ns, "OwnedPropertySubjectIndicator")))
            .Select(asset => (string?)asset.Attribute(XLink + "label"))
            .Where(label => !string.IsNullOrEmpty(label))
            .ToHashSet(StringComparer.Ordinal);

        var linkedLiabilityLabels = deal.Descendants(ns + "RELATIONSHIP")
            .Where(rel => subjectAssetLabels.Contains((string?)rel.Attribute(XLink + "from") ?? string.Empty))
            .Select(rel => (string?)rel.Attribute(XLink + "to"))
            .Where(label => !string.IsNullOrEmpty(label))
            .ToHashSet(StringComparer.Ordinal);

        var linked = liabilities
            .Where(liability => linkedLiabilityLabels.Contains((string?)liability.Attribute(XLink + "label") ?? string.Empty))
            .ToList();
        if (linked.Count > 0)
            return linked;

        var payoffs = liabilities
            .Where(liability => ParseBoolean(GetText(GetLiabilityDetail(liability, ns), ns, "LiabilityPayoffStatusIndicator")))
            .ToList();
        return payoffs.Count > 0 ? payoffs : liabilities;
    }

    private static int DaysLeftInMonth(DateTime now) => DateTime.DaysInMonth(now.Year, now.Month) - now.Day;

    private static PurchaseScenarioDTO MapPurchase(
        XElement message, XNamespace ns, DateTime now, XElement? primaryParty, XElement? secondaryParty,
        XElement? loanOriginator, List<XElement> parties, List<XElement> liabilities, XElement? property,
        decimal loanAmount, decimal interestRate, LoanProgram loanProgram, int term, string? countyName,
        Guid? countyId, int propertyType, int occupancy, decimal? realEstateTax, decimal? hazardInsurance,
        decimal? associationFee, decimal? mortgageInsurance)
    {
        var purchasePrice = ParseDecimal(property, ns, "PropertyEstimatedValueAmount")
            ?? ParseDecimal(message.Descendants(ns + "SALES_CONTRACT").FirstOrDefault(), ns, "SalesContractAmount")
            ?? 0m;
        var downPayment = purchasePrice > 0m ? (purchasePrice - loanAmount) / purchasePrice * 100m : 0m;
        var monthlyTaxPercentage = purchasePrice > 0m && realEstateTax.HasValue
            ? Math.Round(realEstateTax.Value * 12m / purchasePrice * 100m, 5)
            : DefaultMonthlyPropertyTaxPercentage;
        var monthlyPropertyTax = realEstateTax ?? Math.Round(purchasePrice * monthlyTaxPercentage / 100m / 12m);
        var monthlyHazardInsurance = hazardInsurance ?? 0m;
        var prepaidInterestDays = DaysLeftInMonth(now);

        return new PurchaseScenarioDTO
        {
            BorrowerInfo = MapBorrowerInfo(primaryParty, secondaryParty, ns, now),
            PurchaseInfo = new PurchaseInfoDTO
            {
                Id = Guid.NewGuid(),
                PurchasePrice = purchasePrice,
                LoanAmount = loanAmount,
                DownPayment = downPayment,
                AnnualInterestRate = interestRate,
                MipFundingFee = 0m,
                // Must be a number, not null: the portal's purchase screen calls toFixed() on it when loading a quote,
                // and a null aborts the load so none of the imported fields get displayed.
                MiPercent = mortgageInsurance ?? 0m,
                LoanProgram = (int)loanProgram,
                PropertyType = propertyType,
                OccupancyStatus = occupancy,
                CountyID = countyId,
                CountyName = countyName,
                MonthlyPropertyTax = monthlyPropertyTax,
                monthlyPropertyTaxPercentage = monthlyTaxPercentage,
                HazardInsurance = monthlyHazardInsurance,
                AssociationFee = associationFee ?? 0m,
                CreatedAt = now,
                UpdatedAt = now
            },
            BorrowerIncomes = MapBorrowerIncomes(parties, liabilities, ns, now),
            LenderFees = new LenderFeesDTO
            {
                Id = Guid.NewGuid(), AgentName = GetFullName(loanOriginator, ns) ?? string.Empty,
                AppraisalFee = DefaultAppraisalFee, EscrowFees = DefaultEscrowFees,
                TitleFees = DefaultTitleFees, ThirdPartyLenderFee = DefaultThirdPartyLenderFee,
                CreatedAt = now, UpdatedAt = now
            },
            LoanProgram = new LoanProgramDTO
            {
                Id = Guid.NewGuid(), LoanProgram = (int)loanProgram, Price = purchasePrice,
                InterestRate = interestRate, BaseLoanAmount = loanAmount, Term = term,
                PropertyTax = monthlyPropertyTax, HazardInsurance = monthlyHazardInsurance, HoaFee = associationFee ?? 0m,
                MortgageInsurance = mortgageInsurance ?? 0m, CreatedAt = now, UpdatedAt = now
            },
            // The portal unlocks each section only when the ones before it exist, so a null section here
            // leaves every later section locked/blank. Fill them the same way the portal does for a new quote.
            PropertyIncomeOffset = new PropertyIncomeOffsetDTO
            {
                MonthlyGrossRentalIncome = 0m, RentalPercentage = DefaultRentalPercentage,
                SubjectPropertyPITIA = 0m, QualifyingRentalIncome = 0m, NetMonthlyImpactToDTI = 0m
            },
            PrepaidItems = new PrepaidItemsDTO
            {
                Id = Guid.NewGuid(),
                PrepaidInterestDays = prepaidInterestDays,
                PrepaidInterestAmount = Math.Round(loanAmount * (interestRate / 100m) / 365m * prepaidInterestDays),
                HazardInsurance = monthlyHazardInsurance * 12m,
                HazardInsuranceMonths = DefaultHazardInsuranceMonths,
                HazardInsuranceReserves = monthlyHazardInsurance * DefaultHazardInsuranceMonths,
                PropertyTaxMonths = DefaultPropertyTaxMonths,
                PropertyTaxAmount = Math.Round(monthlyPropertyTax * DefaultPropertyTaxMonths)
            },
            MiscFees = new MiscFeesDTO
            {
                Id = Guid.NewGuid(), EarnestMoneyDeposit = 0m, SellerCredit = 0m, LenderCredit = 0m, MiscFee4 = 0m,
                CreatedAt = now, UpdatedAt = now
            }
        };
    }

    private static RefinanceScenarioDTO MapRefinance(
        XElement message, XNamespace ns, DateTime now, XElement? primaryParty, XElement? secondaryParty,
        XElement? loanOriginator, List<XElement> parties, List<XElement> liabilities, XElement? property,
        XElement terms, decimal loanAmount, decimal interestRate, LoanProgram loanProgram, int term,
        string? countyName, Guid? countyId, int propertyType, int occupancy, decimal? realEstateTax,
        decimal? hazardInsurance, decimal? associationFee, decimal? mortgageInsurance)
    {
        var estimatedValue = ParseDecimal(property, ns, "PropertyEstimatedValueAmount")
            ?? ParseDecimal(message.Document?.Descendants(ns + "SUBJECT_PROPERTY").FirstOrDefault(), ns, "PropertyValuationAmount")
            ?? 0m;
        var ltv = estimatedValue > 0m ? Math.Round(loanAmount / estimatedValue * 100m, 2) : 0m;
        var refinance = message.Descendants(ns + "REFINANCE").FirstOrDefault();
        var subjectLiens = SubjectPropertyLiens(liabilities, ns);
        var currentLoanBalance = subjectLiens
            .Where(liability => EqualsIgnoreCase(GetText(GetLiabilityDetail(liability, ns), ns, "LiabilityType"), "MortgageLoan"))
            .Sum(liability => ParseDecimal(GetLiabilityDetail(liability, ns), ns, "LiabilityUnpaidBalanceAmount") ?? 0m);
        var heloc = subjectLiens.FirstOrDefault(liability =>
            EqualsIgnoreCase(GetText(GetLiabilityDetail(liability, ns), ns, "LiabilityType"), "HELOC"));
        var lienPosition = EqualsIgnoreCase(GetText(terms, ns, "LienPriorityType"), "FirstLien") ? 1 : 2;
        var desiredCashOut = ParseDecimal(refinance, ns, "RefinanceCashOutAmount")
            ?? ParseDecimal(refinance, ns, "EstimatedCashOutAmount");
        var refinanceType = MapRefinanceType(GetText(refinance, ns, "RefinanceCashOutDeterminationType"), desiredCashOut);
        // Same formula the portal uses (RefinanceTab): only cash-out refinances have a max-allowed cash-out.
        var maxAllowed = refinanceType == RefinanceTypeCashOut && loanAmount > 0m && currentLoanBalance > 0m
            ? Math.Round(estimatedValue * (ltv / 100m) - currentLoanBalance)
            : 0m;

        return new RefinanceScenarioDTO
        {
            BorrowerInfo = MapRefinanceBorrowerInfo(primaryParty, secondaryParty, ns, now),
            RefinanceInfo = new RefinanceInfoDTO
            {
                Id = Guid.NewGuid(), EstimatedPropertyValue = estimatedValue, LoanAmount = loanAmount, LTV = ltv,
                CurrentLoanBalance = currentLoanBalance, CurrentUnpaidBalance = currentLoanBalance,
                RefinanceType = refinanceType,
                InterestRate = interestRate,
                DesiredCashOut = refinanceType == RefinanceTypeCashOut ? desiredCashOut ?? 0m : 0m,
                MaxAllowed = maxAllowed, MonthlyTaxAmount = realEstateTax,
                AnnualTaxAmount = realEstateTax.HasValue ? realEstateTax.Value * 12m : null,
                // MipRate is a percentage in the portal (FHA default 1.75), not the monthly MI dollar amount.
                MipRate = loanProgram == LoanProgram.FHA ? 1.75m : 0m,
                MI = mortgageInsurance ?? 0m, HazardInsurance = hazardInsurance ?? 0m,
                AssociationFee = associationFee ?? 0m, CreditLimit = ParseDecimal(GetLiabilityDetail(heloc, ns), ns, "CreditLimitAmount"),
                CurrentDrawAmount = ParseDecimal(GetLiabilityDetail(heloc, ns), ns, "LiabilityUnpaidBalanceAmount"),
                PropertyType = propertyType, OccupancyStatus = occupancy, CountyID = countyId, CountyName = countyName,
                CreatedAt = now, UpdatedAt = now
            },
            LoanStructure = new RefinanceLoanStructureDTO
            {
                Id = Guid.NewGuid(), LoanProgram = (int)loanProgram, LienPosition = lienPosition, CreatedAt = now, UpdatedAt = now
            },
            BorrowerIncomes = MapRefinanceBorrowerIncomes(parties, liabilities, ns, now),
            LenderFees = new RefinanceLenderFeesDTO
            {
                Id = Guid.NewGuid(), AgentName = GetFullName(loanOriginator, ns) ?? string.Empty,
                AppraisalFee = DefaultAppraisalFee, EscrowFees = DefaultEscrowFees,
                TitleFees = DefaultTitleFees, ThirdPartyLenderFee = DefaultThirdPartyLenderFee,
                CreatedAt = now, UpdatedAt = now
            },
            LoanProgram = new RefinanceLoanProgramDTO
            {
                Id = Guid.NewGuid(), LoanProgram = (int)loanProgram, Price = estimatedValue,
                InterestRate = interestRate, BaseLoanAmount = loanAmount, Term = term, PropertyTax = realEstateTax,
                HazardInsurance = hazardInsurance, HoaFee = associationFee, MortgageInsurance = mortgageInsurance,
                LTV = ltv, CreatedAt = now, UpdatedAt = now
            }
        };
    }

    private static BorrowerInfoDTO MapBorrowerInfo(XElement? primary, XElement? secondary, XNamespace ns, DateTime now) => new()
    {
        Id = Guid.NewGuid(), BorrowerName = GetFullName(primary, ns) ?? string.Empty, CoBorrowerName = GetFullName(secondary, ns),
        BorrowerCellNumber = GetPhone(primary, ns), CoBorrowerCellNumber = GetPhone(secondary, ns),
        BorrowerEmail = GetEmail(primary, ns), DateOfBirth = GetDateOfBirth(primary, ns), CurrentAddress = GetMailingAddress(primary, ns),
        Ssn = GetSsn(primary, ns), MaritalStatus = GetMaritalStatus(primary, ns), CreatedAt = now, UpdatedAt = now
    };

    private static RefinanceBorrowerInfoDTO MapRefinanceBorrowerInfo(XElement? primary, XElement? secondary, XNamespace ns, DateTime now) => new()
    {
        Id = Guid.NewGuid(), BorrowerName = GetFullName(primary, ns) ?? string.Empty, CoBorrowerName = GetFullName(secondary, ns),
        BorrowerCellNumber = GetPhone(primary, ns), CoBorrowerCellNumber = GetPhone(secondary, ns),
        BorrowerEmail = GetEmail(primary, ns), DateOfBirth = GetDateOfBirth(primary, ns), CurrentAddress = GetMailingAddress(primary, ns),
        Ssn = GetSsn(primary, ns), MaritalStatus = GetMaritalStatus(primary, ns), CreatedAt = now, UpdatedAt = now
    };

    private static List<BorrowerIncomeDTO> MapBorrowerIncomes(List<XElement> parties, List<XElement> liabilities, XNamespace ns, DateTime now) =>
        BorrowerParties(parties, ns).Select(party => new BorrowerIncomeDTO
        {
            Id = Guid.NewGuid(), BorrowerName = GetFullName(party, ns) ?? "Unknown",
            MonthlyIncome = MonthlyIncome(party, ns), Debts = MapDebts(liabilities, ns, now), CreatedAt = now, UpdatedAt = now
        }).ToList();

    private static List<RefinanceBorrowerIncomeDTO> MapRefinanceBorrowerIncomes(List<XElement> parties, List<XElement> liabilities, XNamespace ns, DateTime now) =>
        BorrowerParties(parties, ns).Select(party => new RefinanceBorrowerIncomeDTO
        {
            Id = Guid.NewGuid(), BorrowerName = GetFullName(party, ns) ?? "Unknown",
            MonthlyIncome = MonthlyIncome(party, ns), Debts = MapRefinanceDebts(liabilities, ns, now), CreatedAt = now, UpdatedAt = now
        }).ToList();

    private static IEnumerable<XElement> BorrowerParties(IEnumerable<XElement> parties, XNamespace ns) => parties.Where(party =>
        EqualsIgnoreCase(GetText(party, ns, "PartyRoleType"), "Borrower"));

    private static List<DebtBreakdownDTO> MapDebts(IEnumerable<XElement> liabilities, XNamespace ns, DateTime now) => liabilities
        .Where(liability => !ParseBoolean(GetText(GetLiabilityDetail(liability, ns), ns, "LiabilityExclusionIndicator")))
        .Select(liability =>
        {
            var detail = GetLiabilityDetail(liability, ns);
            return new DebtBreakdownDTO
            {
                Id = Guid.NewGuid(), DebtType = MapDebtType(GetText(detail, ns, "LiabilityType")),
                Balance = ParseDecimal(detail, ns, "LiabilityUnpaidBalanceAmount") ?? 0m,
                MonthlyPayment = ParseDecimal(detail, ns, "LiabilityMonthlyPaymentAmount") ?? 0m, CreatedAt = now, UpdatedAt = now
            };
        }).ToList();

    private static List<RefinanceDebtBreakdownDTO> MapRefinanceDebts(IEnumerable<XElement> liabilities, XNamespace ns, DateTime now) => liabilities
        .Where(liability => !ParseBoolean(GetText(GetLiabilityDetail(liability, ns), ns, "LiabilityExclusionIndicator")))
        .Select(liability =>
        {
            var detail = GetLiabilityDetail(liability, ns);
            return new RefinanceDebtBreakdownDTO
            {
                Id = Guid.NewGuid(), DebtType = MapDebtType(GetText(detail, ns, "LiabilityType")),
                Balance = ParseDecimal(detail, ns, "LiabilityUnpaidBalanceAmount") ?? 0m,
                MonthlyPayment = ParseDecimal(detail, ns, "LiabilityMonthlyPaymentAmount") ?? 0m,
                DebtToBePaidOff = ParseBoolean(GetText(detail, ns, "LiabilityPayoffStatusIndicator")), CreatedAt = now, UpdatedAt = now
            };
        }).ToList();

    private static XElement? FindParty(IEnumerable<XElement> parties, XNamespace ns, string role, string? classification) => parties.FirstOrDefault(party =>
        EqualsIgnoreCase(GetText(party, ns, "PartyRoleType"), role) &&
        (classification is null || EqualsIgnoreCase(GetText(party, ns, "BorrowerClassificationType"), classification)));

    private static LoanProgram MapLoanProgram(string? value) => value?.ToLowerInvariant() switch
    {
        "conventional" => LoanProgram.Conventional, "fha" => LoanProgram.FHA, "va" => LoanProgram.VA,
        _ => LoanProgram.Conventional
    };

    private static int MapPropertyType(XElement? property, XNamespace ns) =>
        (GetText(property, ns, "ConstructionMethodType")?.ToLowerInvariant(), GetText(property, ns, "AttachmentType")?.ToLowerInvariant(), ParseInt(property, ns, "FinancedUnitCount")) switch
        {
            ("sitebuilt", "detached", 1) => (int)PropertyType.SFR,
            ("sitebuilt", "attached", 1) => (int)PropertyType.CondoTownhome,
            ("sitebuilt", "detached", 2) => (int)PropertyType.TwoUnit,
            ("sitebuilt", "detached", 3) => (int)PropertyType.ThreeUnit,
            ("sitebuilt", "detached", 4) => (int)PropertyType.FourUnit,
            _ => (int)PropertyType.SFR
        };

    private static int MapOccupancy(XElement? property, XNamespace ns) => GetText(property, ns, "PropertyUsageType")?.ToLowerInvariant() switch
    {
        "primaryresidence" => (int)OccupancyStatus.OwnerOccupied,
        "secondhome" => (int)OccupancyStatus.SecondHome,
        "investor" => (int)OccupancyStatus.Investment,
        _ => (int)OccupancyStatus.OwnerOccupied
    };

    private static int MapDebtType(string? value) => value?.ToLowerInvariant() switch
    {
        "mortgageloan" => (int)DebtType.MortgagePayment, "installment" => (int)DebtType.Installment,
        "revolving" => (int)DebtType.CreditCard, _ => (int)DebtType.Other
    };

    private static MaritalStatus? GetMaritalStatus(XElement? party, XNamespace ns) => GetText(party, ns, "MaritalStatusType")?.ToLowerInvariant() switch
    {
        // MISMO 3.4 values are Married / Separated / Unmarried; keep the others for vendor variants.
        "married" => MaritalStatus.Married, "single" or "unmarried" => MaritalStatus.Single, "divorced" => MaritalStatus.Divorced,
        "widowed" => MaritalStatus.Widowed, "separated" => MaritalStatus.Separated, _ => null
    };

    private static decimal? GetHousingExpense(IEnumerable<XElement> expenses, XNamespace ns, string type) => expenses
        .Where(expense => EqualsIgnoreCase(GetText(expense, ns, "HousingExpenseType"), type))
        .Select(expense => ParseDecimal(expense, ns, "HousingExpensePaymentAmount")).FirstOrDefault();

    private static decimal MonthlyIncome(XElement party, XNamespace ns) => party.Descendants(ns + "CURRENT_INCOME_ITEM_DETAIL")
        .Sum(detail => ParseDecimal(detail, ns, "CurrentIncomeMonthlyTotalAmount") ?? 0m);

    private static XElement? GetLiabilityDetail(XElement? liability, XNamespace ns) => liability?.Descendants(ns + "LIABILITY_DETAIL").FirstOrDefault();
    private static string? GetFullName(XElement? party, XNamespace ns) => GetText(party?.Descendants(ns + "NAME").FirstOrDefault(), ns, "FullName");
    private static string? GetEmail(XElement? party, XNamespace ns) => GetText(party?.Descendants(ns + "CONTACT_POINT_EMAIL").FirstOrDefault(), ns, "ContactPointEmailValue");
    private static string? GetPhone(XElement? party, XNamespace ns) => party?.Descendants(ns + "CONTACT_POINT_TELEPHONE")
        .FirstOrDefault(point => EqualsIgnoreCase(GetText(point, ns, "ContactPointRoleType") ?? GetText(point, ns, "RoleType"), "Mobile"))
        ?.Let(point => GetText(point, ns, "ContactPointTelephoneValue"));
    private static DateTime? GetDateOfBirth(XElement? party, XNamespace ns) => DateTime.TryParse(GetText(party, ns, "BorrowerBirthDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
    private static string? GetSsn(XElement? party, XNamespace ns) => party?.Descendants(ns + "TAXPAYER_IDENTIFIER")
        .FirstOrDefault(identifier => EqualsIgnoreCase(GetText(identifier, ns, "TaxpayerIdentifierType"), "SocialSecurityNumber"))
        ?.Let(identifier => GetText(identifier, ns, "TaxpayerIdentifierValue"));
    private static string? GetMailingAddress(XElement? party, XNamespace ns)
    {
        var address = party?.Descendants(ns + "ADDRESS").FirstOrDefault(value => EqualsIgnoreCase(GetText(value, ns, "AddressType"), "Mailing"));
        return address is null ? null : string.Join(", ", new[] { GetText(address, ns, "AddressLineText"), GetText(address, ns, "CityName"), GetText(address, ns, "StateCode"), GetText(address, ns, "PostalCode") }.Where(value => !string.IsNullOrWhiteSpace(value))!);
    }
    private static string? GetText(XElement? element, XNamespace ns, string name) => element?.Descendants(ns + name).FirstOrDefault()?.Value.Trim();
    private static decimal? ParseDecimal(XElement? element, XNamespace ns, string name) => decimal.TryParse(GetText(element, ns, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static int ParseInt(XElement? element, XNamespace ns, string name) => int.TryParse(GetText(element, ns, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    private static bool ParseBoolean(string? value) => bool.TryParse(value, out var result) && result;
    private static bool EqualsIgnoreCase(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

internal static class MismoXElementExtensions
{
    public static TResult? Let<TSource, TResult>(this TSource? source, Func<TSource, TResult?> selector) where TSource : class => source is null ? default : selector(source);
}
