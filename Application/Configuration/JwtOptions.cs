using Microsoft.Extensions.Configuration;

namespace Application.Configuration
{
    public sealed class JwtOptions
    {
        public const string SectionName = "Jwt";

        public string Key { get; set; } = string.Empty;
        public string Issuer { get; set; } = string.Empty;
        public string Audience { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;

        public static JwtOptions FromConfiguration(IConfiguration configuration)
        {
            var options = new JwtOptions
            {
                Key = configuration[$"{SectionName}:Key"] ?? string.Empty,
                Issuer = configuration[$"{SectionName}:Issuer"] ?? string.Empty,
                Audience = configuration[$"{SectionName}:Audience"] ?? string.Empty,
                Subject = configuration[$"{SectionName}:Subject"] ?? string.Empty
            };

            options.Validate();
            return options;
        }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Key) || Key.Length < 32)
            {
                throw new InvalidOperationException("Jwt:Key must be configured and at least 32 characters long.");
            }

            if (string.IsNullOrWhiteSpace(Issuer))
            {
                throw new InvalidOperationException("Jwt:Issuer must be configured.");
            }

            if (string.IsNullOrWhiteSpace(Audience))
            {
                throw new InvalidOperationException("Jwt:Audience must be configured.");
            }

            if (string.IsNullOrWhiteSpace(Subject))
            {
                throw new InvalidOperationException("Jwt:Subject must be configured.");
            }
        }
    }
}
