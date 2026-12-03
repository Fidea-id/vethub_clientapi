using Application.Services.Contracts;
using Domain.Entities.Responses.Masters;
using Microsoft.Extensions.Configuration;
using System.Net.Http.Json;

namespace Application.Services.Implementations
{
    public class MasterSessionVersionValidator : ISessionVersionValidator
    {
        private readonly HttpClient _httpClient;
        private readonly string _masterApiUri;

        public MasterSessionVersionValidator(HttpClient httpClient, IConfiguration configuration)
        {
            _httpClient = httpClient;
            var masterApiBaseUrl = configuration["ServiceEndpoints:MasterApiBaseUrl"];
            if (!Uri.TryCreate(masterApiBaseUrl, UriKind.Absolute, out var masterApiUri))
            {
                throw new InvalidOperationException("ServiceEndpoints:MasterApiBaseUrl must be a valid absolute URI.");
            }

            _masterApiUri = masterApiUri.ToString().TrimEnd('/') + "/";
        }

        public async Task<bool> IsValidAsync(int userId, int sessionVersion, CancellationToken cancellationToken = default)
        {
            using var response = await _httpClient.GetAsync($"{_masterApiUri}Auth/Session/Version/{userId}", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var currentSession = await response.Content.ReadFromJsonAsync<SessionVersionResponse>(cancellationToken: cancellationToken);
            return currentSession?.SessionVersion == sessionVersion;
        }
    }
}
