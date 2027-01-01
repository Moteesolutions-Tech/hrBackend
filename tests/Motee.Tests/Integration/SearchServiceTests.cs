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
                FirstName = "Bola",
                LastName = "Okafor",
                Email = "bola@acme.com",
                NormalizedEmail = "BOLA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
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
            ["announcement", "document", "employee", "knowledge", "project", "ticket"],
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

    // An account for somebody other than Bola, since ActAsOrdinaryEmployeeAsync owns
    // that one email. Returns the id so a test can switch between the two.
    private async Task<Guid> AccountForAsync(
        ServiceProvider provider,
        Guid employeeId,
        string handle)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = handle,
                LastName = "Adeyemi",
                Email = $"{handle}@acme.com",
                NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        _ = provider;

        return userId;
    }

    private static void SignIn(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    // ── the knowledge base ──────────────────────────────────────────────────
    //
    // Narrowed by being read through PublishedAsync, which already means "what the
    // company can read". Not gated on its module, deliberately: knowledge is not on
    // the self-service floor, so a gate would hide the staff handbook from every
    // employee holding no access level — the mistake the catalogue's own comment
    // records.

    [SkippableFact]
    public async Task ADraftArticleIsNotFoundAndAPublishedOneIs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // An article needs an author with an employee record; the account owner has
        // none and is permanently in that state.
        _bolaId = await HireAsync(provider, "Bola");
        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Application.Knowledge.IKnowledgeService knowledge =
            Resolve<Application.Knowledge.IKnowledgeService>(provider);

        Application.Knowledge.KnowledgeResult published = await knowledge.CreateAsync(
            new Application.Knowledge.KnowledgeArticleRequest
            {
                Title = "Expenses policy",
                // An article body has a floor of KnowledgeArticles.ShortestBody.
                Body = "Claim within thirty days, attach the receipt, and send it "
                    + "to your line manager for approval.",
                Status = Domain.Knowledge.ArticleStatus.Published,
            });

        Assert.True(
            published.Outcome == Application.Knowledge.KnowledgeOutcome.Succeeded,
            $"{published.Outcome} {published.Refusal}");

        Application.Knowledge.KnowledgeResult draft = await knowledge.CreateAsync(
            new Application.Knowledge.KnowledgeArticleRequest
            {
                Title = "Expenses policy rewrite",
                Body = "Still being written, so nobody outside the authors should "
                    + "be able to turn it up in a search.",
                Status = Domain.Knowledge.ArticleStatus.Draft,
            });

        Assert.True(
            draft.Outcome == Application.Knowledge.KnowledgeOutcome.Succeeded,
            draft.Outcome.ToString());

        SearchResultDto found = await SearchAsync(provider, "Expenses", ["knowledge"]);

        SearchHitDto hit = Assert.Single(found.Hits);

        Assert.Equal("Expenses policy", hit.Title);
        Assert.Equal("Knowledge Base", hit.Group);
    }

    // ── the help desk ───────────────────────────────────────────────────────

    // Somebody else's ticket is not theirs to find. MineAsync is the narrowing, which
    // is why the search reads it rather than the ticket table.
    [SkippableFact]
    public async Task OnlyTheCallersOwnTicketsAreFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await HireAsync(provider, "Chidi");

        // Each raises their own. Recording a ticket for somebody else needs the agent
        // grant, which an ordinary employee does not hold — so two accounts rather
        // than one acting for both.
        Guid chidiUserId = await AccountForAsync(provider, chidi, "chidi");

        _bolaId = await HireAsync(provider, "Bola");
        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Guid bolaUserId = provider
            .GetRequiredService<PostgresFixture.StubRequestContext>().UserId is string held
            ? Guid.Parse(held)
            : Guid.Empty;

        Application.Helpdesk.TicketResult mine =
            await Resolve<Application.Helpdesk.IHelpdeskService>(provider).RaiseAsync(
                new Application.Helpdesk.TicketRequest
                {
                    Subject = "Laptop keyboard broken",
                    Description = "The E key sticks.",
                },
                asAgent: false);

        Assert.True(mine.Succeeded, mine.Outcome.ToString());

        SignIn(provider, chidiUserId);

        Application.Helpdesk.TicketResult theirs =
            await Resolve<Application.Helpdesk.IHelpdeskService>(provider).RaiseAsync(
                new Application.Helpdesk.TicketRequest
                {
                    Subject = "Laptop screen broken",
                    Description = "Cracked in transit.",
                },
                asAgent: false);

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());

        // Back as Bola, who should find one of the two.
        SignIn(provider, bolaUserId);

        SearchResultDto found = await SearchAsync(provider, "Laptop", ["ticket"]);

        SearchHitDto hit = Assert.Single(found.Hits);

        Assert.Equal("Laptop keyboard broken", hit.Title);
        Assert.Equal("Help Desk", hit.Group);

        // The reference is what somebody quotes in a chase-up email.
        Assert.Contains(mine.Ticket!.Reference, hit.Subtitle);
    }

    // But somebody who works the queue finds the queue. Search read MineAsync for
    // everybody, so an agent looking for the ticket a colleague had just mentioned
    // found nothing - the one group of people for whom searching tickets is the job.
    [SkippableFact]
    public async Task SomebodyWhoWorksTheQueueFindsAColleaguesTicket()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await HireAsync(provider, "Chidi");
        Guid chidiUserId = await AccountForAsync(provider, chidi, "chidi");

        SignIn(provider, chidiUserId);

        Application.Helpdesk.TicketResult theirs =
            await Resolve<Application.Helpdesk.IHelpdeskService>(provider).RaiseAsync(
                new Application.Helpdesk.TicketRequest
                {
                    Subject = "Laptop screen broken",
                    Description = "Cracked in transit.",
                },
                asAgent: false);

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());

        // The owner holds everything, which is how an agent reaches the queue.
        SignIn(provider, _ownerUserId);

        SearchResultDto found = await SearchAsync(provider, "Laptop", ["ticket"]);

        SearchHitDto hit = Assert.Single(found.Hits);

        Assert.Equal("Laptop screen broken", hit.Title);
        Assert.Contains(theirs.Ticket!.Reference, hit.Subtitle);
    }

    // The reference, not only the subject: somebody searching a ticket usually has the
    // number in front of them.
    [SkippableFact]
    public async Task ATicketIsFoundByItsReference()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");
        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Application.Helpdesk.TicketResult raised =
            await Resolve<Application.Helpdesk.IHelpdeskService>(provider).RaiseAsync(
                new Application.Helpdesk.TicketRequest
                {
                    Subject = "Payslip missing",
                    Description = "June is not there.",
                },
                asAgent: false);

        Assert.True(raised.Succeeded, raised.Outcome.ToString());

        SearchResultDto found = await SearchAsync(
            provider, raised.Ticket!.Reference, ["ticket"]);

        Assert.Equal("Payslip missing", Assert.Single(found.Hits).Title);
    }

    // ── projects ────────────────────────────────────────────────────────────
    //
    // The last kind to arrive, and it waited on a reason that turned out to be the wrong
    // one. This file used to say projects could not be searched because
    // ProjectService.ListAsync narrows nothing — so a search over it would return other
    // people's work.
    //
    // The register not narrowing is not an accident, though: workspace.projects has no
    // employee-side screen and is not granted to the Employee level, so it is a
    // management register rather than personal data with a filter missing. What that
    // means for search is the opposite of what was assumed — the risk is not that a
    // manager sees too much, it is that search becomes a *wider* door than the register
    // and shows project names, clients and budgets to employees who have no projects
    // screen at all.
    //
    // So this kind carries a ScopeModule, which is the catalogue's existing answer to
    // "how much of this may the caller see". Whoever holds the module sees what the
    // register would show them; whoever holds nothing gets what the file's own opening
    // comment always promised an employee would find — "a project they are on".

    private async Task<Guid> ProjectAsync(
        ServiceProvider provider,
        string name,
        string code,
        Guid? ownerEmployeeId = null,
        Guid? allocatedEmployeeId = null)
    {
        Guid projectId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Projects.Add(new Domain.Projects.Project
        {
            Id = projectId,
            TenantId = _tenantId,
            Name = name,
            Code = code,
            OwnerEmployeeId = ownerEmployeeId,
            StartOn = new DateOnly(2026, 1, 1),
            EndOn = new DateOnly(2026, 12, 31),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        if (allocatedEmployeeId is Guid member)
        {
            seed.ProjectAllocations.Add(new Domain.Projects.ProjectAllocation
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                ProjectId = projectId,
                EmployeeId = member,
                ProjectRole = "Engineer",
                AllocationPercent = 50,
                StartOn = new DateOnly(2026, 1, 1),
            });
        }

        await seed.SaveChangesAsync();

        _ = provider;

        return projectId;
    }

    // The owner holds the bypass, so they see the register whole — which is what an
    // HR or finance caller holding workspace.projects gets too.
    [SkippableFact]
    public async Task SomebodyWhoMaySeeTheRegisterFindsEveryProject()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ProjectAsync(provider, "Apollo platform rebuild", "APL");
        await ProjectAsync(provider, "Apollo data migration", "APLD");

        SearchResultDto found = await SearchAsync(provider, "Apollo", ["project"]);

        Assert.Equal(2, found.Hits.Count);
        Assert.All(found.Hits, hit => Assert.Equal("Projects", hit.Group));
    }

    // An ordinary employee holds nothing on this module, so the register is closed to
    // them — and search must not be the way round it. They find the one they are on.
    [SkippableFact]
    public async Task AnEmployeeFindsOnlyTheProjectsTheyAreOn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");

        await ProjectAsync(provider, "Apollo platform rebuild", "APL", allocatedEmployeeId: _bolaId);
        await ProjectAsync(provider, "Apollo data migration", "APLD");

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        SearchResultDto found = await SearchAsync(provider, "Apollo", ["project"]);

        Assert.Equal("Apollo platform rebuild", Assert.Single(found.Hits).Title);
    }

    // Owning one counts as being on it. A project lead is not always in the allocation
    // table — somebody has to be able to find the thing they are accountable for.
    [SkippableFact]
    public async Task OwningAProjectIsEnoughToFindIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");

        await ProjectAsync(provider, "Apollo platform rebuild", "APL", ownerEmployeeId: _bolaId);
        await ProjectAsync(provider, "Apollo data migration", "APLD");

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Assert.Equal(
            "Apollo platform rebuild",
            Assert.Single((await SearchAsync(provider, "Apollo", ["project"])).Hits).Title);
    }

    // And nothing at all for somebody on none of them, rather than the register.
    [SkippableFact]
    public async Task AnEmployeeOnNoProjectFindsNone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        _bolaId = await HireAsync(provider, "Bola");

        await ProjectAsync(provider, "Apollo platform rebuild", "APL");

        await ActAsOrdinaryEmployeeAsync(provider, _bolaId);

        Assert.Empty((await SearchAsync(provider, "Apollo", ["project"])).Hits);
    }
}
