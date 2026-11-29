using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Documents;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Search;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The navbar search.
//
// The catalogue carries no permission gate on purpose, so every one of these tests is
// about the narrowing inside a kind — which is now the only thing standing between a
// search box and somebody else's records. A search is the easiest place in a product to
// leak something: it spans every module at once, it is on every page, and a hit is a
// line of real content rather than a row somebody went looking for.
//
// Bola holds no access level. The directory must find Ada; nothing else must.
[Collection(PostgresCollection.Name)]
public class SearchServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _bolaId;
    private Guid _folderId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _folderId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.DocumentFolders.Add(new DocumentFolder
            {
                Id = _folderId,
                TenantId = _tenantId,
                Name = "HR filing",
                Type = FolderType.Custom,
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISearchService Search(ServiceProvider provider) =>
        Resolve<ISearchService>(provider);

    private async Task<Guid> HireAsync(ServiceProvider provider, string first) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _engineeringId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    // Acting as somebody holding no access level at all — what an ordinary employee is.
    private async Task ActAsOrdinaryEmployeeAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                FirstName = "Bola",
                LastName = "Okafor",
                Email = "bola@acme.com",
                NormalizedEmail = "BOLA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    private void Document(MoteeDbContext seed, string name, AssignmentScope assignment, Guid? uploader)
    {
        seed.HrDocuments.Add(new HrDocument
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Name = name,
            Category = DocumentCategory.Policy,
            FolderId = _folderId,
            Assignment = assignment,
            UploadedByEmployeeId = uploader,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    private static Task<SearchResultDto> SearchAsync(
        ServiceProvider provider,
        string query,
        IReadOnlyList<string>? types = null) =>
        Search(provider).SearchAsync(new SearchRequest { Query = query, Types = types });

    // ── the directory ───────────────────────────────────────────────────────

    // Open by design: a staff search that hid colleagues at other sites would be worse
    // than no search. What keeps it safe is the fields, which the next test pins.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeCanFindAColleagueInTheDirectory()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada");
        _bolaId = await HireAsync(provider, "Bola");

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        SearchResultDto found = await SearchAsync(provider, "Ada", ["employee"]);

        SearchHitDto hit = Assert.Single(found.Hits);

        Assert.Equal("employee", hit.Type);
        Assert.Equal("Ada Adeyemi", hit.Title);
        Assert.Equal("Engineer · Engineering", hit.Subtitle);
    }

    // The thing that makes an open directory safe is what a hit carries. If a field
    // beyond these ever appears on SearchHitDto, the directory stops being a directory
    // — so the shape is pinned here rather than trusted to review.
    [Fact]
    public void ADirectoryHitCarriesNothingBeyondAPassAndAJobTitle()
    {
        string[] fields =
        [
            .. typeof(SearchHitDto)
                .GetProperties()
                .Select(property => property.Name)
                .Order(),
        ];

        Assert.Equal(["Group", "Id", "Subtitle", "Title", "Type"], fields);
    }

    // ── documents ───────────────────────────────────────────────────────────

    // The handbook is aimed at everybody, so an employee holding nothing must find it:
    // a search that cannot find the staff handbook is not a safer product.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeFindsACompanyWideDocument()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Document(seed, "Employee Handbook 2026", AssignmentScope.Global, uploader: null);
            await seed.SaveChangesAsync();
        }

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        SearchHitDto hit = Assert.Single(
            (await SearchAsync(provider, "handbook", ["document"])).Hits);

        Assert.Equal("document", hit.Type);
        Assert.Equal("Employee Handbook 2026", hit.Title);
    }

    // The leak the narrowing exists to stop. A colleague's own upload is assigned to
    // nobody and shared with nobody, and must not surface because the name matched.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeDoesNotFindAColleaguesDocument()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada");
        _bolaId = await HireAsync(provider, "Bola");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Document(seed, "Ada medical note", AssignmentScope.Specific, adaId);
            await seed.SaveChangesAsync();
        }

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Assert.Empty((await SearchAsync(provider, "medical", ["document"])).Hits);
    }

    // And their own upload is theirs to find.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeFindsTheirOwnUpload()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Document(seed, "Bola passport scan", AssignmentScope.Specific, _bolaId);
            await seed.SaveChangesAsync();
        }

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Assert.Equal(
            "Bola passport scan",
            Assert.Single((await SearchAsync(provider, "passport", ["document"])).Hits).Title);
    }

    // ── the term and the limit ──────────────────────────────────────────────

    // A command palette fires a request on every keystroke, and one letter matches most
    // of the company. The cheapest thing to do with "a" is nothing.
    [SkippableFact]
    public async Task ASingleCharacterSearchesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada");

        Assert.Empty((await SearchAsync(provider, "a")).Hits);

        // Still reports what it would have searched, so a client can tell this from
        // "you may not search anything".
        Assert.NotEmpty((await SearchAsync(provider, "a")).Searched);
    }

    [SkippableFact]
    public async Task TheLimitIsPerKindAndCapped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        foreach (string name in new[] { "Ada", "Adaeze", "Adanna", "Adaobi" })
        {
            await HireAsync(provider, name);
        }

        SearchResultDto two = await Search(provider).SearchAsync(new SearchRequest
        {
            Query = "Ada",
            Types = ["employee"],
            Limit = 2,
        });

        Assert.Equal(2, two.Hits.Count);

        // Above the ceiling is clamped rather than refused: a client asking for a
        // thousand gets the ceiling, not an error on a keystroke.
        SearchResultDto clamped = await Search(provider).SearchAsync(new SearchRequest
        {
            Query = "Ada",
            Types = ["employee"],
            Limit = 1_000,
        });

        Assert.True(clamped.Hits.Count <= SearchRequest.MaxLimit);
    }

    // Every kind at once, which is what the navbar sends.
    [SkippableFact]
    public async Task SearchingEverythingSpansTheKindsAndSaysWhichItSearched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Document(seed, "Ada onboarding checklist", AssignmentScope.Global, uploader: null);
            await seed.SaveChangesAsync();
        }

        SearchResultDto found = await SearchAsync(provider, "Ada");

        Assert.Equal(
            ["announcement", "document", "employee"],
            found.Searched.Order().ToArray());

        // One of each kind that matched, grouped so a palette can head them.
        Assert.Contains(found.Hits, hit => hit.Type == "employee");
        Assert.Contains(found.Hits, hit => hit.Type == "document");
        Assert.All(found.Hits, hit => Assert.False(string.IsNullOrWhiteSpace(hit.Group)));
    }

    // Every declared kind has a reader. The service throws for a kind it cannot read,
    // so this would fail loudly rather than quietly returning fewer groups.
    [SkippableFact]
    public async Task EveryDeclaredKindCanBeSearched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        foreach (SearchableKind kind in SearchCatalogue.All)
        {
            SearchResultDto found = await SearchAsync(provider, "anything", [kind.Key]);

            Assert.Equal([kind.Key], found.Searched.ToArray());
        }
    }
}
