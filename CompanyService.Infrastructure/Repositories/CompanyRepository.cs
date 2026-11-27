using CompanyService.Domain.Entities;
using CompanyService.Domain.Interfaces;
using CompanyService.Infrastructure.DbContext;
using CompanyService.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CompanyService.Infrastructure.Repositories {
    public class CompanyRepository(
        CompanyDbContext context,
        CompanyDataRoute route,
        ILogger<CompanyRepository> logger,
        CompanyReplicaDbContext? replica = null
        ) : ICompanyRepository {
        public async Task<List<Company>> GetAllAsync(CancellationToken cancellationToken) {
            route.ReadSource = "primary";
            if (replica is not null) {
                try {
                    var companies = await replica.Companies.AsNoTracking().ToListAsync(cancellationToken);
                    route.ReadSource = "replica";
                    return companies;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                    && (PostgresAvailability.IsUnavailable(ex) || ex is PostgresException
                        { SqlState: PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.SerializationFailure })) {
                    logger.LogWarning(ex, "Company replica unavailable, retrying catalog on primary");
                    route.ReadSource = "primary-fallback";
                }
            }

            return await context.Companies.AsNoTracking().ToListAsync(cancellationToken);
        }

        public Task<Company?> GetByIdAsync(Guid id, CancellationToken cancellationToken) {
            route.ReadSource = "primary";
            return context.Companies.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        }

        public Task<Company?> GetByEmailAsync(string email, CancellationToken cancellationToken) {
            route.ReadSource = "primary";
            return context.Companies.AsNoTracking().FirstOrDefaultAsync(c => c.Email == email, cancellationToken);
        }

        public async Task AddAsync(Company company, CancellationToken cancellationToken) {
            await context.Companies.AddAsync(company, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task UpdateAsync(Company company, CancellationToken cancellationToken) {
            context.Companies.Update(company);
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task DeleteAsync(Company company, CancellationToken cancellationToken) {
            context.Companies.Remove(company);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
