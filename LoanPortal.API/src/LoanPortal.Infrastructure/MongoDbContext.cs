using Microsoft.Extensions.Options;
using MongoDB.Driver;
using LoanPortal.Infrastructure.Models;
using LoanPortal.Core.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LoanPortal.Infrastructure
{
    public class MongoDbContext
    {
        private readonly IMongoDatabase _database;
        private readonly MongoDbSettings _settings;

        public MongoDbContext(IOptions<MongoDbSettings> options)
        {
            _settings = options.Value;
            var client = new MongoClient(_settings.ConnectionString);
            _database = client.GetDatabase(_settings.DatabaseName);

            var importJobs = _database.GetCollection<ImportJobDocument>("import_jobs");
            importJobs.Indexes.CreateOne(new CreateIndexModel<ImportJobDocument>(
                Builders<ImportJobDocument>.IndexKeys
                    .Ascending(job => job.UserId)
                    .Descending(job => job.CreatedAt)));
        }

        public IMongoCollection<PreApprovalDocument> PreApprovals =>
            _database.GetCollection<PreApprovalDocument>("PreApprovals");

        public IMongoCollection<ImportJobDocument> ImportJobs =>
            _database.GetCollection<ImportJobDocument>("import_jobs");

        public IMongoCollection<UserEntity> Users =>
            _database.GetCollection<UserEntity>("Users");

        public IMongoCollection<CompanyEntity> Companies =>
            _database.GetCollection<CompanyEntity>("Companies");

        public IMongoCollection<TeamEntity> Teams =>
            _database.GetCollection<TeamEntity>("Teams");

        public IMongoCollection<CountyLoanLimitEntity> CountyLoanLimits =>
            _database.GetCollection<CountyLoanLimitEntity>("CountyLoanLimits");

        public IMongoCollection<IncomeCalculationDocument> IncomeCalculations =>
            _database.GetCollection<IncomeCalculationDocument>("IncomeCalculations");

        public IMongoCollection<LOEmploymentLinkDocument> LOEmploymentLinks =>
            _database.GetCollection<LOEmploymentLinkDocument>("LOEmploymentLinks");

        public IMongoCollection<BorrowerEmploymentDetails> BorrowerEmployments =>
            _database.GetCollection<BorrowerEmploymentDetails>("BorrowerEmploymentDetails");

        /// <summary>Stores in-app notifications for all users.</summary>
        public IMongoCollection<NotificationDocument> Notifications =>
            _database.GetCollection<NotificationDocument>("Notifications");

        public IMongoCollection<QuoteShareDocument> QuoteShares =>
            _database.GetCollection<QuoteShareDocument>("QuoteShares");
    }
}
