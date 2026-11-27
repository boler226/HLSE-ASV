using Microsoft.EntityFrameworkCore;

namespace CompanyService.Infrastructure.DbContext;

public sealed class CompanyReplicaDbContext(DbContextOptions<CompanyReplicaDbContext> options)
    : CompanyDbContext(options);
