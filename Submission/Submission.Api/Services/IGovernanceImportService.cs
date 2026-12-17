using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.ViewModels;
using FiveSafesTes.Core.Services;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json;
using Serilog;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services.Contract;

namespace Submission.Api.Services;

public interface IGovernanceImportService
{
    Task<List<string>> ApplyConfigAsync(DirectorGovernanceConfig config, string performedBy, string? ipAddress, Func<Tre, bool, Task>? onTreSaved = null, Func<Project, List<Tre>, bool, Task>? onProjectSaved = null);
}

public class GovernanceImportService : IGovernanceImportService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ITreProvisioningService _treProvisioningService;
    private readonly IKeycloakAdminService _keycloakAdminService;
    private readonly IProjectStorageProvisioningService _projectStorage;
    private readonly IKeycloakMinioUserService _keycloakMinioUserService;
    private readonly MinioSettings _minioSettings;

    public GovernanceImportService(ApplicationDbContext dbContext, ITreProvisioningService treProvisioningService, IKeycloakAdminService keycloakAdminService, 
        IProjectStorageProvisioningService projectStorage, IKeycloakMinioUserService keycloakMinioUserService, MinioSettings minioSettings)
    {
        _dbContext = dbContext;
        _treProvisioningService = treProvisioningService;
        _keycloakAdminService = keycloakAdminService;
        _minioSettings = minioSettings;
        _projectStorage = projectStorage;
        _keycloakMinioUserService = keycloakMinioUserService;
    }

    /// <summary>
    /// Creates and sets up the TREs defined in a Director Governance JSON config file.
    /// </summary>
    /// <param name="config">The Deserialized Governance config.</param>
    /// <param name="onTreSaved">The function that should be invoked when a TRE is saved.</param>
    /// <param name="onProjectSaved">The function that should be invoked when a project is saved.</param>
    /// <returns>A list containing a result message that describes the outcome for each TRE processed.</returns>
    public async Task<List<string>> ApplyConfigAsync(DirectorGovernanceConfig config, string performedBy, string? ipAddress, Func<Tre, bool, Task>? onTreSaved = null, Func<Project, List<Tre>, bool, Task>? onProjectSaved = null)
    {
        List<string> results = new();

        List<GovernanceProduct> fiveSafesTesProjects = (config.EnabledProducts ?? new())
            .Where(x => x.ProductMetadata?.Name?.StartsWith("5SAFETES", StringComparison.OrdinalIgnoreCase) == true).ToList();

        if (fiveSafesTesProjects.Count == 0)
        {
            results.Add("5S-TES is not an enabled product in this configuration. No TREs created.");
            return results;
        }

        List<int> treIdsToCreate = fiveSafesTesProjects.SelectMany(x => x.AssignedTres ?? new List<int>()).Distinct().ToList();
        List<Tre> importedTres = new();
        List<User> importedUsers = new();

        foreach (int treId in treIdsToCreate)
        {
            GovernanceTre? configTre = config.ConsortiumTres?.FirstOrDefault(x => x.Id == treId);
            if (configTre == null)
            {
                results.Add($"TRE id {treId} is assigned to a 5S-TES product but not found in consortiumTres. Skipped.");
                continue;
            }

            GovernanceUser? adminUser = config.PresentUsers?.FirstOrDefault(x => x.RepresentedTreId == treId
                && string.Equals(x.Role, "admin", StringComparison.OrdinalIgnoreCase));

            if (adminUser == null)
            {
                results.Add($"TRE '{configTre.Name}' has no user with role 'admin' for this TRE. Skipped.");
                continue;
            }

            Tre? existing = _dbContext.Tres.FirstOrDefault(x => x.Name.ToLower() == configTre.Name.ToLower().Trim());
            bool isNew = existing == null;
            Tre tre = existing ?? new Tre { Name = configTre.Name.Trim(), FormData = string.Empty };

            tre.AdminUsername = await ResolveUsernameAsync(adminUser.Email);
            tre.About = configTre.OtherInformation;

            await _treProvisioningService.StoreTreWithServiceAccountAsync(tre, isNew);

            tre.FormData = BuildTreFormData(tre);
            await _dbContext.SaveChangesAsync();

            await ControllerHelpers.AddAuditLogEntry(isNew ? LogType.AddTre : LogType.UpdateTre, null, null, tre, null, tre.FormData, performedBy, ipAddress, _dbContext);

            try
            {
                await _keycloakAdminService.SetTreAdminCustodianAttributeAsync(adminUser.Email, tre.Name);
                await _keycloakAdminService.AssignTreAdminRoleAsync(adminUser.Email);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "{Function} Failed to set custodian attribute for TRE admin {AdminUsername}.", "GovernanceImportService", tre.AdminUsername);
            }

            importedTres.Add(tre);

            List<GovernanceUser> treUsers = config.PresentUsers?.Where(x => x.RepresentedTreId == treId).ToList() ?? new();

            // Create the config-defined users if they don't already exist and add them to the project.
            foreach (GovernanceUser governanceUser in treUsers)
            {
                User? user = importedUsers.FirstOrDefault(x => x.Email.ToLower() == governanceUser.Email.ToLower().Trim())
                ?? _dbContext.Users.FirstOrDefault(x => x.Email.ToLower() == governanceUser.Email.ToLower().Trim());

                if (user == null)
                {
                    string email = governanceUser.Email.Trim();
                    user = new User { Name = await ResolveUsernameAsync(email), Email = email, FormData = string.Empty };
                    _dbContext.Users.Add(user);
                    await ControllerHelpers.AddAuditLogEntry(LogType.AddUser, user, null, null, null, null, performedBy, ipAddress, _dbContext);
                }
                else if (string.Equals(user.Name, user.Email, StringComparison.OrdinalIgnoreCase))
                {
                    // Imported before they had a Keycloak account, so their email was used as the username - try again!
                    user.Name = await ResolveUsernameAsync(user.Email);
                }

                // Display name only. Name must stay the Keycloak username, which logins are matched on.
                user.FullName = $"{governanceUser.FirstName} {governanceUser.LastName}".Trim();

                if (!importedUsers.Contains(user))
                {
                    importedUsers.Add(user);
                }
            }

            string message = $"TRE '{tre.Name}' {(isNew ? "created" : "updated")}, admin set to {tre.AdminUsername}.";
            Log.Information("{Function} {Message}", "GovernanceImportService", message);
            results.Add(message);

            if (onTreSaved != null)
            {
                await onTreSaved(tre, isNew);
            }
        }

        if (importedTres.Count > 0 && !string.IsNullOrWhiteSpace(config.Name))
        {
            await UpsertProjectAsync(config, importedTres, importedUsers, results, performedBy, ipAddress, onProjectSaved);
        }

        return results;
    }

    /// <summary>
    /// Creates or updates a project representing a given consortium, linking its TREs respectively.
    /// </summary>
    /// <param name="config">The imported configuration from Director Governance.</param>
    /// <param name="tres">The list of TREs that have been created from the Director Governance config.</param>
    /// <param name="users">The list of users that have been created from the Director Governance config.</param>
    /// <param name="results">A list containing a result message describing the outcome for each TRE processed.</param>
    private async Task UpsertProjectAsync(DirectorGovernanceConfig config, List<Tre> tres, List<User> users,
        List<string> results, string performedBy, string? ipAddress, Func<Project, List<Tre>, bool, Task>? onProjectSaved)
    {
        string displayName = config.Name.Trim();
        string projectName = _projectStorage.SanitiseProjectName(displayName);

        if (string.IsNullOrEmpty(projectName))
        {
            results.Add($"Project '{displayName}' skipped: its name has no letters or digits.");
            return;
        }

        Project? existing = _dbContext.Projects.FirstOrDefault(x => x.Name.ToLower() == projectName.ToLower());
        bool isNew = existing == null;

        // The project must not become visible until its buckets are named.
        await using IDbContextTransaction transaction = await _dbContext.Database.BeginTransactionAsync();

        Project project = existing ?? new()
        {
            Name = projectName,
            Display = displayName,
            StartDate = DateTime.UtcNow,
            EndDate = DateTime.UtcNow.AddYears(3), // TODO check how we choose end date
            SubmissionBucket = "",
            OutputBucket = "",
            FormData = string.Empty,
            Tres = [],
            Users = [],
            Submissions = []
        };

        project.ProjectDescription = config.Description ?? project.ProjectDescription ?? "";

        if (isNew) _dbContext.Projects.Add(project);

        List<Tre> addedTres = new();
        foreach (Tre tre in tres)
        {
            if (project.Tres.Any(t => t.Id == tre.Id)) continue;
            project.Tres.Add(tre);
            addedTres.Add(tre);
        }

        List<User> addedUsers = new();
        foreach (User user in users)
        {
            if (project.Users.Contains(user)) continue;
            project.Users.Add(user);
            addedUsers.Add(user);
        }

        await _dbContext.SaveChangesAsync();

        try
        {
            await _projectStorage.ProvisionAsync(project);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            Log.Error(ex, "{Function} Storage provisioning failed for project '{Project}'; nothing was saved.",
                "GovernanceImportService", displayName);
            results.Add($"Project '{displayName}' not {(isNew ? "created" : "updated")}: storage provisioning failed ({ex.Message}).");
            return;
        }

        project.FormData = BuildProjectFormData(project);
        await _dbContext.SaveChangesAsync();

        // Inside the transaction, so a rolled-back import leaves no audit entries behind.
        await ControllerHelpers.AddAuditLogEntry(isNew ? LogType.AddProject : LogType.UpdateProject, null, project, null, null, project.FormData, performedBy, ipAddress, _dbContext);

        foreach (Tre tre in addedTres)
        {
            await ControllerHelpers.AddAuditLogEntry(LogType.AddTreToProject, null, project, tre, null, null, performedBy, ipAddress, _dbContext);
        }

        foreach (User user in addedUsers)
        {
            await ControllerHelpers.AddAuditLogEntry(LogType.AddUserToProject, user, project, null, null, null, performedBy, ipAddress, _dbContext);
        }

        await transaction.CommitAsync();

        await GrantMembersBucketAccessAsync(project);

        string message = $"Project '{project.Name}' {(isNew ? "created" : "updated")}, linked to {tres.Count} TRE(s).";
        Log.Information("{Function} {Message}", "GovernanceImportService", message);
        results.Add(message);

        if (onProjectSaved != null) await onProjectSaved(project, tres, isNew);
    }

    /// <summary>
    /// The import's equivalent of ProjectController.AddUserMembership → AddUserToMinioBucket, using the
    /// Keycloak admin token because there is no logged-in user. The attribute update skips values that are
    /// already present, so it is safe to repeat for every member on each import.
    /// </summary>
    private async Task GrantMembersBucketAccessAsync(Project project)
    {
        string adminToken;
        try
        {
            adminToken = await _keycloakAdminService.GetAdminAccessTokenAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Function} Could not get a Keycloak admin token; members of '{Project}' were not given bucket access.", "GovernanceImportService", project.Name);
            return;
        }

        foreach (User user in project.Users)
        {
            try
            {
                foreach (string bucket in new[] { project.SubmissionBucket, project.OutputBucket })
                {
                    bool granted = await _keycloakMinioUserService.SetMinioUserAttribute(adminToken, user.Name, _minioSettings.AttributeName, bucket.ToLower() + "_policy");

                    if (!granted)
                    {
                        Log.Warning("{Function} Could not give {User} access to {Bucket}; they may not exist in Keycloak yet.", "GovernanceImportService", user.Name, bucket);
                    }
                }
            }
            catch (Exception ex)
            {
                // Never block the import: an admin can grant access from the project page, or the next import retries.
                Log.Error(ex, "{Function} Failed to give {User} access to the buckets of project '{Project}'.", "GovernanceImportService", user.Name, project.Name);
            }
        }
    }

    private async Task<string> ResolveUsernameAsync(string email)
    {
        try
        {
            string? username = await _keycloakAdminService.GetUsernameByEmailAsync(email);
            if (!string.IsNullOrWhiteSpace(username)) return username;

            Log.Warning("{Function} No Keycloak user for {Email}; using the email as username until they exist.", "GovernanceImportService", email);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Function} Keycloak lookup failed for {Email}; using the email as username.", "GovernanceImportService", email);
        }

        return email;
    }

    /// <summary>
    /// Builds the JSON that gets loaded by the project edit form (form.io).
    /// </summary>
    private static string BuildProjectFormData(Project project)
    {
        return JsonConvert.SerializeObject(new
        {
            project.Id,
            project.Name,
            project.Display,
            project.StartDate,
            project.EndDate,
            project.ProjectDescription,
            project.ProjectOwner,
            project.ProjectContact,
            project.MarkAsEmbargoed,
            project.ProjectType
        });
    }

    /// <summary>
    /// Builds the JSON that gets loaded by the TRE edit form (form.io).
    /// </summary>
    private static string BuildTreFormData(Tre tre)
    {
        return JsonConvert.SerializeObject(new
        {
            tre.Id,
            tre.Name,
            tre.AdminUsername,
            tre.About
        });
    }
}
