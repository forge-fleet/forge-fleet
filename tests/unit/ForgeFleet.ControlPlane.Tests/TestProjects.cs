using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Seeds a project for the store tests that create runs directly instead of through the endpoint. The
/// run row has a foreign key to a project, so a store test that inserts a run needs one; the endpoint
/// tests get theirs from <see cref="ControlPlaneFactory"/>. SPEC §10, ADR-0030.
/// </summary>
internal static class TestProjects
{
    public const string OwnerId = "operator-test";

    /// <summary>
    /// Seeds the project and returns its database-assigned identity. The column is generated, so a test
    /// cannot choose it; each test class holds the value it got instead of sharing static state across
    /// classes that xUnit runs in parallel. SPEC §10, ADR-0030.
    /// </summary>
    public static async Task<long> SeedAsync(ControlPlaneDbContext db)
    {
        var existing = await db.Projects.FirstOrDefaultAsync(p => p.OwnerActorId == OwnerId);
        if (existing is not null)
        {
            return existing.ProjectId;
        }

        var project = new ProjectRecord
        {
            OwnerActorId = OwnerId,
            DisplayName = "Test project",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.ProjectId;
    }
}
