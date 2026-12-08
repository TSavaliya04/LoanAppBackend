using System.Text;
using LoanPortal.Core.Entities;
using LoanPortal.Core.Repositories;
using LoanPortal.Core.Services;
using LoanPortal.Shared.Enum;
using Moq;
using Xunit;

namespace LoanPortal.Tests.Services.Import
{
    public class MismoToDtoMapperTests
    {
        private readonly AriveXmlParser _parser = new();
        private readonly MismoToDtoMapper _mapper;

        public MismoToDtoMapperTests()
        {
            var countyRepository = new Mock<ICountyLoanLimitRepository>();
            countyRepository.Setup(r => r.FindByNameAsync(It.IsAny<string>()))
                .ReturnsAsync((CountyLoanLimitEntity?)null);
            _mapper = new MismoToDtoMapper(countyRepository.Object);
        }

        [Fact]
        public async Task Purchase_WithEmptyRefinanceContainer_IsImportedAsPurchase()
        {
            // Regression: purchase exports can carry an empty <REFINANCE/> element; that used to route them to Refinance.
            var dto = await ImportAsync("Purchase", extraLoanXml: "<REFINANCE/>");

            Assert.Equal((int)LoanType.Purchase, dto.LoanType);
            Assert.NotNull(dto.Scenarios![0].Purchase);
            Assert.Null(dto.Scenarios[0].Refinance);
        }

        [Fact]
        public async Task Purchase_IsImportedAsPurchase()
        {
            var dto = await ImportAsync("Purchase");

            Assert.Equal((int)LoanType.Purchase, dto.LoanType);
            Assert.NotNull(dto.Scenarios![0].Purchase);
        }

        [Theory]
        [InlineData("Refinance")]
        [InlineData("CashOutRefinance")]
        [InlineData("NoCashOutRefinance")]
        public async Task Refinance_IsImportedAsRefinance(string purpose)
        {
            var dto = await ImportAsync(purpose,
                extraLoanXml: "<REFINANCE><RefinanceCashOutDeterminationType>CashOut</RefinanceCashOutDeterminationType></REFINANCE>");

            Assert.Equal((int)LoanType.Refinance, dto.LoanType);
            Assert.NotNull(dto.Scenarios![0].Refinance);
            Assert.Null(dto.Scenarios[0].Purchase);
        }

        [Fact]
        public async Task PurposeFromSubjectLoan_WinsOverRelatedLoan()
        {
            var dto = await ImportAsync("Purchase",
                relatedLoanXml: @"<LOAN LoanRoleType=""RelatedLoan""><TERMS_OF_LOAN><LoanPurposeType>Refinance</LoanPurposeType></TERMS_OF_LOAN></LOAN>",
                relatedLoanFirst: true);

            Assert.Equal((int)LoanType.Purchase, dto.LoanType);
        }

        [Fact]
        public async Task NoPurpose_FallsBackToPopulatedRefinanceBlock()
        {
            var refi = await ImportAsync(purpose: null,
                extraLoanXml: "<REFINANCE><RefinanceCashOutDeterminationType>NoCashOut</RefinanceCashOutDeterminationType></REFINANCE>");
            var purchase = await ImportAsync(purpose: null, extraLoanXml: "<REFINANCE/>");

            Assert.Equal((int)LoanType.Refinance, refi.LoanType);
            Assert.Equal((int)LoanType.Purchase, purchase.LoanType);
        }

        [Fact]
        public async Task Purchase_FillsEverySectionSoThePortalCanLoadIt()
        {
            var dto = await ImportAsync("Purchase", extraLoanXml: @"
        <AMORTIZATION><AMORTIZATION_RULE>
          <LoanAmortizationPeriodCount>360</LoanAmortizationPeriodCount>
          <LoanAmortizationPeriodType>Month</LoanAmortizationPeriodType>
        </AMORTIZATION_RULE></AMORTIZATION>");
            var purchase = dto.Scenarios![0].Purchase!;

            // A null MiPercent crashed the portal's quote load, leaving every field blank.
            Assert.Equal(0m, purchase.PurchaseInfo!.MiPercent);
            // Null sections keep all later sections locked in the portal.
            Assert.NotNull(purchase.PropertyIncomeOffset);
            Assert.NotNull(purchase.PrepaidItems);
            Assert.NotNull(purchase.MiscFees);
            Assert.NotNull(purchase.LenderFees);
            Assert.NotNull(purchase.LoanProgram);
            Assert.NotEmpty(purchase.BorrowerIncomes!);
            // The portal stores the term in years.
            Assert.Equal(30, purchase.LoanProgram!.Term);
        }

        [Fact]
        public async Task County_WithCountySuffix_MatchesPortalCountyName()
        {
            var countyId = Guid.NewGuid();
            var countyRepository = new Mock<ICountyLoanLimitRepository>();
            countyRepository.Setup(r => r.FindByNameAsync(It.IsAny<string>())).ReturnsAsync((string name) =>
                string.Equals(name, "Los Angeles", StringComparison.OrdinalIgnoreCase)
                    ? new CountyLoanLimitEntity { Id = countyId, County = "Los Angeles" }
                    : null);
            var mapper = new MismoToDtoMapper(countyRepository.Object);

            var xml = BuildXml("Purchase", extraLoanXml: "", relatedLoanXml: "", relatedLoanFirst: false,
                collateralXml: @"<COLLATERALS><COLLATERAL><SUBJECT_PROPERTY><ADDRESS>
                  <CountyName>Los Angeles County</CountyName></ADDRESS></SUBJECT_PROPERTY></COLLATERAL></COLLATERALS>");
            var dto = await mapper.MapAsync(_parser.Parse(Encoding.UTF8.GetBytes(xml)), Guid.NewGuid());

            Assert.Equal(countyId, dto.Scenarios![0].Purchase!.PurchaseInfo!.CountyID);
            Assert.Equal("Los Angeles", dto.Scenarios[0].Purchase!.PurchaseInfo!.CountyName);
        }

        // Mirrors ARIVE's refinance layout: the existing mortgage carries its own TERMS_OF_LOAN and the
        // owned-property ASSET carries its own PROPERTY_DETAIL, both ahead of the subject LOAN in the document.
        private const string AriveRefinanceXml = @"<?xml version=""1.0""?>
<MESSAGE xmlns=""http://www.mismo.org/residential/2009/schemas"" xmlns:xlink=""http://www.w3.org/1999/xlink"">
  <DEAL_SETS><DEAL_SET><DEALS><DEAL>
    <ASSETS>
      <ASSET xlink:label=""ASSET_1""><OWNED_PROPERTY>
        <OWNED_PROPERTY_DETAIL><OwnedPropertySubjectIndicator>true</OwnedPropertySubjectIndicator></OWNED_PROPERTY_DETAIL>
        <PROPERTY><PROPERTY_DETAIL><PropertyEstimatedValueAmount>1000000.00</PropertyEstimatedValueAmount></PROPERTY_DETAIL></PROPERTY>
      </OWNED_PROPERTY></ASSET>
      <ASSET xlink:label=""ASSET_2""><OWNED_PROPERTY>
        <OWNED_PROPERTY_DETAIL><OwnedPropertySubjectIndicator>false</OwnedPropertySubjectIndicator></OWNED_PROPERTY_DETAIL>
      </OWNED_PROPERTY></ASSET>
    </ASSETS>
    <COLLATERALS><COLLATERAL><SUBJECT_PROPERTY>
      <ADDRESS><CountyName>Honolulu County</CountyName></ADDRESS>
      <PROPERTY_DETAIL>
        <AttachmentType>Attached</AttachmentType><ConstructionMethodType>SiteBuilt</ConstructionMethodType>
        <FinancedUnitCount>1</FinancedUnitCount><PropertyEstimatedValueAmount>800000.00</PropertyEstimatedValueAmount>
        <PropertyUsageType>SecondHome</PropertyUsageType>
      </PROPERTY_DETAIL>
    </SUBJECT_PROPERTY></COLLATERAL></COLLATERALS>
    <LIABILITIES>
      <LIABILITY xlink:label=""LIABILITY_1""><LIABILITY_DETAIL>
        <LiabilityMonthlyPaymentAmount>3000.00</LiabilityMonthlyPaymentAmount>
        <LiabilityPayoffStatusIndicator>true</LiabilityPayoffStatusIndicator>
        <LiabilityType>MortgageLoan</LiabilityType><LiabilityUnpaidBalanceAmount>400000.00</LiabilityUnpaidBalanceAmount>
        <EXTENSION><MISMO><TERMS_OF_LOAN><LienPriorityType>FirstLien</LienPriorityType></TERMS_OF_LOAN></MISMO></EXTENSION>
      </LIABILITY_DETAIL></LIABILITY>
      <LIABILITY xlink:label=""LIABILITY_2""><LIABILITY_DETAIL>
        <LiabilityMonthlyPaymentAmount>2000.00</LiabilityMonthlyPaymentAmount>
        <LiabilityType>MortgageLoan</LiabilityType><LiabilityUnpaidBalanceAmount>250000.00</LiabilityUnpaidBalanceAmount>
      </LIABILITY_DETAIL></LIABILITY>
    </LIABILITIES>
    <LOANS><LOAN LoanRoleType=""SubjectLoan"">
      <AMORTIZATION><AMORTIZATION_RULE>
        <LoanAmortizationPeriodCount>180</LoanAmortizationPeriodCount><LoanAmortizationPeriodType>Month</LoanAmortizationPeriodType>
      </AMORTIZATION_RULE></AMORTIZATION>
      <REFINANCE>{REFINANCE}</REFINANCE>
      <TERMS_OF_LOAN>
        <BaseLoanAmount>600000.00</BaseLoanAmount><LienPriorityType>FirstLien</LienPriorityType>
        <LoanPurposeType>Refinance</LoanPurposeType><MortgageType>Conventional</MortgageType>
        <NoteRatePercent>6.750</NoteRatePercent>
      </TERMS_OF_LOAN>
    </LOAN></LOANS>
    <PARTIES><PARTY>
      <INDIVIDUAL><NAME><FullName>Test Borrower</FullName></NAME></INDIVIDUAL>
      <ROLES><ROLE xlink:label=""BORROWER_1"">
        <BORROWER><BORROWER_DETAIL><BorrowerClassificationType>Primary</BorrowerClassificationType></BORROWER_DETAIL></BORROWER>
        <ROLE_DETAIL><PartyRoleType>Borrower</PartyRoleType></ROLE_DETAIL>
      </ROLE></ROLES>
    </PARTY></PARTIES>
    <RELATIONSHIPS>
      <RELATIONSHIP xlink:from=""ASSET_1"" xlink:to=""LIABILITY_1""/>
      <RELATIONSHIP xlink:from=""ASSET_2"" xlink:to=""LIABILITY_2""/>
    </RELATIONSHIPS>
  </DEAL></DEALS></DEAL_SET></DEAL_SETS>
</MESSAGE>";

        private Task<PreApprovalDTO> ImportRefinanceAsync(string refinanceXml) =>
            _mapper.MapAsync(_parser.Parse(Encoding.UTF8.GetBytes(AriveRefinanceXml.Replace("{REFINANCE}", refinanceXml))), Guid.NewGuid());

        [Fact]
        public async Task Refinance_ReadsSubjectLoanAndSubjectProperty_NotLiabilityOrAssetCopies()
        {
            var refi = (await ImportRefinanceAsync(
                "<RefinanceCashOutDeterminationType>CashOut</RefinanceCashOutDeterminationType>" +
                "<RefinanceCashOutAmount>100000.00</RefinanceCashOutAmount>")).Scenarios![0].Refinance!;

            Assert.Equal(600000m, refi.RefinanceInfo!.LoanAmount);
            Assert.Equal(6.750m, refi.RefinanceInfo.InterestRate);
            Assert.Equal(800000m, refi.RefinanceInfo.EstimatedPropertyValue);
            Assert.Equal(75m, refi.RefinanceInfo.LTV);
            Assert.Equal((int)PropertyType.CondoTownhome, refi.RefinanceInfo.PropertyType);
            Assert.Equal((int)OccupancyStatus.SecondHome, refi.RefinanceInfo.OccupancyStatus);
            Assert.Equal(15, refi.LoanProgram!.Term);
            // Only the lien on the subject property, not the mortgage on the borrower's other property.
            Assert.Equal(400000m, refi.RefinanceInfo.CurrentLoanBalance);
        }

        [Fact]
        public async Task Refinance_CashOut_UsesPortalValueTwo_WithCashOutAndMaxAllowed()
        {
            var info = (await ImportRefinanceAsync(
                "<RefinanceCashOutDeterminationType>CashOut</RefinanceCashOutDeterminationType>" +
                "<RefinanceCashOutAmount>100000.00</RefinanceCashOutAmount>")).Scenarios![0].Refinance!.RefinanceInfo!;

            Assert.Equal(2, info.RefinanceType);
            Assert.Equal(100000m, info.DesiredCashOut);
            Assert.Equal(200000m, info.MaxAllowed); // 800,000 x 75% - 400,000
        }

        [Theory]
        [InlineData("<RefinanceCashOutDeterminationType>NoCashOut</RefinanceCashOutDeterminationType>")]
        [InlineData("<RefinanceCashOutDeterminationType>LimitedCashOut</RefinanceCashOutDeterminationType>")]
        [InlineData("")]
        public async Task Refinance_NotCashOut_UsesPortalValueOne(string refinanceXml)
        {
            var info = (await ImportRefinanceAsync(refinanceXml)).Scenarios![0].Refinance!.RefinanceInfo!;

            Assert.Equal(1, info.RefinanceType);
            Assert.Equal(0m, info.DesiredCashOut);
            Assert.Equal(0m, info.MaxAllowed);
        }

        [Fact]
        public async Task Refinance_NoDetermination_ButCashOutAmount_IsCashOut()
        {
            var info = (await ImportRefinanceAsync("<RefinanceCashOutAmount>50000.00</RefinanceCashOutAmount>"))
                .Scenarios![0].Refinance!.RefinanceInfo!;

            Assert.Equal(2, info.RefinanceType);
        }

        private async Task<PreApprovalDTO> ImportAsync(
            string? purpose, string extraLoanXml = "", string relatedLoanXml = "", bool relatedLoanFirst = false)
        {
            var xml = BuildXml(purpose, extraLoanXml, relatedLoanXml, relatedLoanFirst, collateralXml: "");
            return await _mapper.MapAsync(_parser.Parse(Encoding.UTF8.GetBytes(xml)), Guid.NewGuid());
        }

        private static string BuildXml(
            string? purpose, string extraLoanXml, string relatedLoanXml, bool relatedLoanFirst, string collateralXml)
        {
            var purposeXml = purpose is null ? "" : $"<LoanPurposeType>{purpose}</LoanPurposeType>";
            var subjectLoan = $@"<LOAN LoanRoleType=""SubjectLoan"">
        {extraLoanXml}
        <TERMS_OF_LOAN>
          <BaseLoanAmount>400000</BaseLoanAmount>
          {purposeXml}
          <MortgageType>Conventional</MortgageType>
          <NoteRatePercent>6.5</NoteRatePercent>
        </TERMS_OF_LOAN>
      </LOAN>";
            var loans = relatedLoanFirst ? relatedLoanXml + subjectLoan : subjectLoan + relatedLoanXml;

            var xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<MESSAGE xmlns=""http://www.mismo.org/residential/2009/schemas"">
  <DEAL_SETS><DEAL_SET><DEALS><DEAL>
    {collateralXml}
    <LOANS>{loans}</LOANS>
    <PARTIES>
      <PARTY>
        <INDIVIDUAL><NAME><FullName>Jane Borrower</FullName></NAME></INDIVIDUAL>
        <ROLES><ROLE>
          <ROLE_DETAIL><PartyRoleType>Borrower</PartyRoleType></ROLE_DETAIL>
          <BORROWER><BORROWER_DETAIL><BorrowerClassificationType>Primary</BorrowerClassificationType></BORROWER_DETAIL></BORROWER>
        </ROLE></ROLES>
      </PARTY>
    </PARTIES>
  </DEAL></DEALS></DEAL_SET></DEAL_SETS>
</MESSAGE>";

            return xml;
        }
    }
}
