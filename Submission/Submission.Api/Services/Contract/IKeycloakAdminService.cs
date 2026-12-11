namespace Submission.Api.Services.Contract
{
    public interface IKeycloakAdminService
    {
        Task<(string clientUuid, string clientId, string clientSecret)> CreateServiceAccountAsync(string treName);
        Task<bool> DeleteServiceAccountAsync(string clientUuid);
        Task<string> GetServiceAccountTokenAsync(string clientId, string clientSecret);
        Task<bool> SetTreAdminCustodianAttributeAsync(string adminEmail, string treName);
        Task<bool> AssignTreAdminRoleAsync(string adminEmail);
        Task<string> GetAdminAccessTokenAsync();
        Task<string?> GetUsernameByEmailAsync(string email);
    }
}
