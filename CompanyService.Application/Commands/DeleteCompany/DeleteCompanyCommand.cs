using CompanyService.Application.Behaviors;
using MediatR;

namespace CompanyService.Application.Commands.DeleteCompany {
    public record DeleteCompanyCommand(Guid Id) : IRequest, ICacheInvalidatingCommand
    {
        public IReadOnlyCollection<string> CacheKeysToInvalidate =>
            [CacheKeys.AllCompanies, CacheKeys.CompanyById(Id)];
    }
}
