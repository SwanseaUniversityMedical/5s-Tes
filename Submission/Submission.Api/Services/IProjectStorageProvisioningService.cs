using System.Text.RegularExpressions;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Services;
using Submission.Api.Repositories.DbContexts;

namespace Submission.Api.Services;

public interface IProjectStorageProvisioningService
{
    Task ProvisionAsync(Project project);
    string SanitiseProjectName(string name);
}

public class ProjectStorageProvisioningService : IProjectStorageProvisioningService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IMinioHelper _minioHelper;
    private readonly IProjectS3AccessKeyService _projectS3AccessKeyService;

    public ProjectStorageProvisioningService(ApplicationDbContext dbContext, IMinioHelper minioHelper, IProjectS3AccessKeyService projectS3AccessKeyService)
    {
        _dbContext = dbContext;
        _minioHelper = minioHelper;
        _projectS3AccessKeyService = projectS3AccessKeyService;
    }

    public async Task ProvisionAsync(Project project)
    {
        if (project.Id == 0)
        {
            throw new InvalidOperationException("Project must be saved before its storage can be provisioned.");
        }

        // Bucket names need the database-assigned id, so they are set after the first save.
        if (string.IsNullOrWhiteSpace(project.SubmissionBucket) || string.IsNullOrWhiteSpace(project.OutputBucket))
        {
            // Generate bucket names after the database has assigned the project ID.
            project.SubmissionBucket = GenerateRandomName(project.Id.ToString()) + "submission";
            project.OutputBucket = GenerateRandomName(project.Id.ToString()) + "output";
            await _dbContext.SaveChangesAsync();
        }

        await EnsureBucketAsync(project.SubmissionBucket);
        await EnsureBucketAsync(project.OutputBucket);

        ProjectS3AccessKey? credentials = await _projectS3AccessKeyService.EnsureAccessKeyAsync(
            project.Id, project.Name, project.SubmissionBucket, project.OutputBucket);

        if (credentials == null)
        {
            throw new Exception($"Failed to create scoped S3 credentials for project {project.Id}.");
        }
    }

    private async Task EnsureBucketAsync(string bucketName)
    {
        if (!await _minioHelper.CreateBucket(bucketName))
        {
            throw new Exception($"Failed to create bucket {bucketName}.");
        }

        if (!await _minioHelper.CreateBucketPolicy(bucketName))
        {
            throw new Exception($"Failed to create policy for bucket {bucketName}.");
        }
    }

    public string SanitiseProjectName(string name)
    {
        return Regex.Replace(name.Trim(), "[^a-zA-Z0-9]", "");
    }

    private static string GenerateRandomName(string prefix)
    {
        return prefix + Random.Shared.Next(1000, 9999);
    }
}
