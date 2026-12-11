using FluentValidation;

namespace AutomateX.Common;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public interface IPagedQuery
{
    int Page { get; }
    int PageSize { get; }
}

public sealed class PagedQueryValidator : AbstractValidator<IPagedQuery>
{
    private const int MaxPage = 100_000;
    private const int MaxPageSize = 100;

    public PagedQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, MaxPage);
        RuleFor(x => x.PageSize).InclusiveBetween(1, MaxPageSize);
    }
}
