using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using FiveSafesTes.Core.Models.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using Submission.Api.Services.Contract;

namespace Submission.Api.Services
{
    public class KeycloakAdminService : IKeycloakAdminService
    {
        private readonly SubmissionKeyCloakSettings _keycloakSettings;
        private readonly IConfiguration _configuration;

        public KeycloakAdminService(SubmissionKeyCloakSettings keycloakSettings, IConfiguration configuration)
        {
            _keycloakSettings = keycloakSettings;
            _configuration = configuration;
        }

        public async Task<(string clientUuid, string clientId, string clientSecret)> CreateServiceAccountAsync(string treName)
        {
            var clientId = GenerateClientId(treName);
            var adminToken = await GetAdminTokenAsync();
            var serviceAccountRole = GetServiceAccountRole();

            var clientUuid = await CreateClientAsync(adminToken, clientId, treName);
            var clientSecret = await GetClientSecretAsync(adminToken, clientUuid);
            await AssignRealmRoleToServiceAccountAsync(adminToken, clientUuid, clientId, serviceAccountRole);

            Log.Information("{Function} Created service account {ClientId} for TRE {TreName} with role {Role}",
                "CreateServiceAccountAsync", clientId, treName, serviceAccountRole);

            return (clientUuid, clientId, clientSecret);
        }

        public async Task<bool> DeleteServiceAccountAsync(string clientUuid)
        {
            var adminToken = await GetAdminTokenAsync();
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var url = $"{baseUrl}/admin/realms/{realm}/clients/{clientUuid}";
            var response = await client.DeleteAsync(url);

            if (response.IsSuccessStatusCode)
            {
                Log.Information("{Function} Deleted Keycloak client {ClientUuid}", "DeleteServiceAccountAsync", clientUuid);
                return true;
            }

            var content = await response.Content.ReadAsStringAsync();
            Log.Error("{Function} Failed to delete client {ClientUuid}. Status: {Status}, Response: {Response}",
                "DeleteServiceAccountAsync", clientUuid, response.StatusCode, content);
            return false;
        }

        public async Task<string> GetServiceAccountTokenAsync(string clientId, string clientSecret)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;
            var url = $"{baseUrl}/realms/{realm}/protocol/openid-connect/token";

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "client_id", clientId },
                { "client_secret", clientSecret },
                { "grant_type", "client_credentials" }
            });

            var response = await client.PostAsync(url, tokenRequest);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to get service account token for {ClientId}. Status: {Status}, Response: {Response}",
                    "GetServiceAccountTokenAsync", clientId, response.StatusCode, content);
                throw new Exception($"Failed to get Keycloak service account token: {response.StatusCode}");
            }

            var tokenResponse = JObject.Parse(content);
            return tokenResponse["access_token"]?.ToString()
                ?? throw new Exception("Service account token response did not contain access_token");
        }

        private async Task<string> GetAdminTokenAsync()
        {
            var baseUrl = GetKeycloakBaseUrl();
            var adminUsername = _configuration["KeycloakAdmin:Username"];
            var adminPassword = _configuration["KeycloakAdmin:Password"];

            var url = $"{baseUrl}/realms/{_keycloakSettings.Realm}/protocol/openid-connect/token";

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "client_id", "admin-cli" },
                { "username", adminUsername },
                { "password", adminPassword },
                { "grant_type", "password" }
            });

            var response = await client.PostAsync(url, tokenRequest);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to get admin token. Status: {Status}, Response: {Response}",
                    "GetAdminTokenAsync", response.StatusCode, content);
                throw new Exception($"Failed to get Keycloak admin token: {response.StatusCode}");
            }

            var tokenResponse = JObject.Parse(content);
            return tokenResponse["access_token"]?.ToString()
                ?? throw new Exception("Admin token response did not contain access_token");
        }

        private async Task<string> CreateClientAsync(string adminToken, string clientId, string treName)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var clientPayload = new
            {
                clientId = clientId,
                name = $"TRE Agent - {treName}",
                enabled = true,
                protocol = "openid-connect",
                publicClient = false,
                serviceAccountsEnabled = true,
                clientAuthenticatorType = "client-secret",
                directAccessGrantsEnabled = false,
                standardFlowEnabled = false
            };

            var json = JsonConvert.SerializeObject(clientPayload);
            var url = $"{baseUrl}/admin/realms/{realm}/clients";

            var response = await client.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                Log.Warning("{Function} Client {ClientId} already exists, retrieving existing client",
                    "CreateClientAsync", clientId);
                return await GetClientUuidByClientIdAsync(adminToken, clientId);
            }

            if (!response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                Log.Error("{Function} Failed to create client {ClientId}. Status: {Status}, Response: {Response}",
                    "CreateClientAsync", clientId, response.StatusCode, content);
                throw new Exception($"Failed to create Keycloak client: {response.StatusCode} - {content}");
            }

            var locationHeader = response.Headers.Location?.ToString();
            if (!string.IsNullOrEmpty(locationHeader))
            {
                return locationHeader.Split('/').Last();
            }

            return await GetClientUuidByClientIdAsync(adminToken, clientId);
        }

        private async Task<string> GetClientUuidByClientIdAsync(string adminToken, string clientId)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var url = $"{baseUrl}/admin/realms/{realm}/clients?clientId={clientId}";
            var response = await client.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            var clients = JArray.Parse(content);
            if (clients.Count == 0)
            {
                throw new Exception($"Client {clientId} not found in Keycloak");
            }

            return clients[0]["id"]?.ToString()
                ?? throw new Exception($"Client {clientId} found but has no UUID");
        }

        private async Task AssignRealmRoleToServiceAccountAsync(string adminToken, string clientUuid, string clientId, string roleName)
        {
            var serviceAccountUserId = await GetServiceAccountUserIdAsync(adminToken, clientUuid);
            var role = await GetRealmRoleAsync(adminToken, roleName);
            await AssignRealmRoleToUserAsync(adminToken, serviceAccountUserId, role);

            Log.Information("{Function} Assigned realm role {Role} to service account for client {ClientId}",
                "AssignRealmRoleToServiceAccountAsync", roleName, clientId);
        }

        private async Task<string> GetServiceAccountUserIdAsync(string adminToken, string clientUuid)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var url = $"{baseUrl}/admin/realms/{realm}/clients/{clientUuid}/service-account-user";
            var response = await client.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to get service account user for client {ClientUuid}. Status: {Status}, Response: {Response}",
                    "GetServiceAccountUserIdAsync", clientUuid, response.StatusCode, content);
                throw new Exception($"Failed to get Keycloak service account user: {response.StatusCode}");
            }

            var user = JObject.Parse(content);
            return user["id"]?.ToString()
                ?? throw new Exception($"Service account user for client {clientUuid} has no id");
        }

        private async Task<JObject> GetRealmRoleAsync(string adminToken, string roleName)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var url = $"{baseUrl}/admin/realms/{realm}/roles/{roleName}";
            var response = await client.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Realm role {Role} not found. Status: {Status}, Response: {Response}",
                    "GetRealmRoleAsync", roleName, response.StatusCode, content);
                throw new Exception($"Keycloak realm role '{roleName}' was not found: {response.StatusCode}");
            }

            return JObject.Parse(content);
        }

        private async Task AssignRealmRoleToUserAsync(string adminToken, string userId, JObject role)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var rolePayload = new[]
            {
                new
                {
                    id = role["id"]?.ToString(),
                    name = role["name"]?.ToString()
                }
            };

            var json = JsonConvert.SerializeObject(rolePayload);
            var url = $"{baseUrl}/admin/realms/{realm}/users/{userId}/role-mappings/realm";
            var response = await client.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to assign realm role to user {UserId}. Status: {Status}, Response: {Response}",
                    "AssignRealmRoleToUserAsync", userId, response.StatusCode, content);
                throw new Exception($"Failed to assign Keycloak realm role: {response.StatusCode}");
            }
        }

        private async Task<string> GetClientSecretAsync(string adminToken, string clientUuid)
        {
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using var client = new HttpClient(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var url = $"{baseUrl}/admin/realms/{realm}/clients/{clientUuid}/client-secret";
            var response = await client.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to get client secret for {ClientUuid}. Status: {Status}",
                    "GetClientSecretAsync", clientUuid, response.StatusCode);
                throw new Exception($"Failed to get client secret: {response.StatusCode}");
            }

            var secretResponse = JObject.Parse(content);
            return secretResponse["value"]?.ToString()
                ?? throw new Exception("Client secret response did not contain value");
        }

        private string GetServiceAccountRole()
        {
            var role = _configuration["KeycloakAdmin:ServiceAccountRole"];
            if (string.IsNullOrWhiteSpace(role))
            {
                throw new InvalidOperationException(
                    "KeycloakAdmin:ServiceAccountRole must be configured in appsettings or environment variables.");
            }

            return role;
        }

        private string GetKeycloakBaseUrl()
        {
            var baseUrl = _keycloakSettings.BaseUrl;
            var realmSuffix = $"/realms/{_keycloakSettings.Realm}";
            if (baseUrl.EndsWith(realmSuffix))
            {
                baseUrl = baseUrl.Substring(0, baseUrl.Length - realmSuffix.Length);
            }
            return baseUrl;
        }

        private static string GenerateClientId(string treName)
        {
            var slug = Regex.Replace(treName.ToLower().Trim(), @"[^a-z0-9]+", "-").Trim('-');
            return $"tre-agent-{slug}";
        }

        public async Task<bool> SetTreAdminCustodianAttributeAsync(string adminEmail, string treName)
        {
            var adminToken = await GetAdminTokenAsync();
            var baseUrl = GetKeycloakBaseUrl();
            var realm = _keycloakSettings.Realm;

            using HttpClient client = new(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new("Bearer", adminToken);

            HttpResponseMessage searchResponse = await client.GetAsync($"{baseUrl}/admin/realms/{realm}/users?email={Uri.EscapeDataString(adminEmail)}&exact=true");
            JArray users = JArray.Parse(await searchResponse.Content.ReadAsStringAsync());
            JToken? user = users.FirstOrDefault();

            if (user == null)
            {
                Log.Error("{Function} No Keycloak user found for {Email}.", "SetTreAdminCustodianAttributeAsync", adminEmail);
                return false;
            }

            string userId = user["id"]!.ToString();
            HttpResponseMessage getResponse = await client.GetAsync($"{baseUrl}/admin/realms/{realm}/users/{userId}");
            JObject userObj = JObject.Parse(await getResponse.Content.ReadAsStringAsync());

            if (userObj["attributes"] is not JObject attributes)
            {
                attributes = new();
                userObj["attributes"] = attributes;
            }

            if (attributes["custodian"] is JArray existingValues)
            {
                bool alreadyPresent = existingValues.Any(v => string.Equals(v?.ToString(), treName, StringComparison.OrdinalIgnoreCase));

                if (!alreadyPresent)
                {
                    existingValues.Add(treName);
                }
            }
            else
            {
                attributes["custodian"] = new JArray(treName);
            }

            StringContent content = new(userObj.ToString(), Encoding.UTF8, "application/json");
            HttpResponseMessage putResponse = await client.PutAsync($"{baseUrl}/admin/realms/{realm}/users/{userId}", content);

            if (!putResponse.IsSuccessStatusCode)
            {
                Log.Error("{Function} Failed to set custodian attribute for {Email}. Status: {Status}", "SetTreAdminCustodianAttributeAsync", adminEmail, putResponse.StatusCode);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Gives a TRE's admin user the dare-tre-admin realm role.
        /// </summary>
        /// <returns>False if no Keycloak user has this email yet.</returns>
        public async Task<bool> AssignTreAdminRoleAsync(string adminEmail)
        {
            string adminToken = await GetAdminTokenAsync();
            string baseUrl = GetKeycloakBaseUrl();
            string realm = _keycloakSettings.Realm;

            using HttpClient client = new(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new("Bearer", adminToken);

            HttpResponseMessage searchResponse = await client.GetAsync($"{baseUrl}/admin/realms/{realm}/users?email={Uri.EscapeDataString(adminEmail)}&exact=true");
            JArray users = JArray.Parse(await searchResponse.Content.ReadAsStringAsync());
            string? userId = users.FirstOrDefault()?["id"]?.ToString();

            if (userId == null)
            {
                Log.Warning("{Function} No Keycloak user found for {Email}; the dare-tre-admin role was not assigned.", "AssignTreAdminRoleAsync", adminEmail);
                return false;
            }

            JObject role = await GetRealmRoleAsync(adminToken, "dare-tre-admin");
            await AssignRealmRoleToUserAsync(adminToken, userId, role);

            Log.Information("{Function} Assigned the dare-tre-admin role to {Email}.", "AssignTreAdminRoleAsync", adminEmail);
            return true;
        }

        public Task<string> GetAdminAccessTokenAsync()
        {
            return GetAdminTokenAsync();
        }

        public async Task<string?> GetUsernameByEmailAsync(string email)
        {
            string adminToken = await GetAdminTokenAsync();
            string baseUrl = GetKeycloakBaseUrl();
            string realm = _keycloakSettings.Realm;

            using HttpClient client = new(_keycloakSettings.getProxyHandler);
            client.DefaultRequestHeaders.Authorization = new("Bearer", adminToken);

            HttpResponseMessage response = await client.GetAsync($"{baseUrl}/admin/realms/{realm}/users?email={Uri.EscapeDataString(email)}&exact=true");

            if (!response.IsSuccessStatusCode)
            {
                Log.Error("{Function} Keycloak user search failed for {Email}. Status: {Status}", nameof(GetUsernameByEmailAsync), email, response.StatusCode);
                return null;
            }

            JArray users = JArray.Parse(await response.Content.ReadAsStringAsync());
            return users.FirstOrDefault()?["username"]?.ToString();
        }
    }
}
