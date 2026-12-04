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

        private async Task<PreApprovalDTO> ImportAsync(
            string? purpose, string extraLoanXml = "", string relatedLoanXml = "", bool relatedLoanFirst = false)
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

            return await _mapper.MapAsync(_parser.Parse(Encoding.UTF8.GetBytes(xml)), Guid.NewGuid());
        }
    }
}
