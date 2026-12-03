using Domain.Interfaces;
using Domain.Interfaces.Clients;
using Infrastructure.Data;
using Infrastructure.Email;
using Infrastructure.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Mail;

namespace Infrastructure
{
    public static class ConfigureServices
    {
        public static IServiceCollection AddInfrastructureServices(this IServiceCollection services, IConfiguration configuration)
        {
            var tenantConnectionString = configuration.GetConnectionString("TenantDb");
            var masterConnectionString = configuration.GetConnectionString("MasterDb");
            var smtpHost = configuration["Smtp:Host"];
            var smtpPortValue = configuration["Smtp:Port"];
            var smtpUsername = configuration["Smtp:Username"];
            var smtpPassword = configuration["Smtp:Password"];
            var smtpFromEmail = configuration["Smtp:FromEmail"];
            var smtpFromName = configuration["Smtp:FromName"];

            if (string.IsNullOrWhiteSpace(tenantConnectionString))
            {
                throw new InvalidOperationException("ConnectionStrings:TenantDb must be configured.");
            }

            if (string.IsNullOrWhiteSpace(masterConnectionString))
            {
                throw new InvalidOperationException("ConnectionStrings:MasterDb must be configured.");
            }

            if (!int.TryParse(smtpPortValue, out var smtpPort) || smtpPort <= 0)
            {
                throw new InvalidOperationException("Smtp:Port must be a valid port.");
            }

            if (string.IsNullOrWhiteSpace(smtpHost) || string.IsNullOrWhiteSpace(smtpUsername) ||
                string.IsNullOrWhiteSpace(smtpPassword) || string.IsNullOrWhiteSpace(smtpFromEmail) ||
                string.IsNullOrWhiteSpace(smtpFromName))
            {
                throw new InvalidOperationException("Smtp configuration is incomplete.");
            }

            services.AddTransient<IDBFactory, DBFactory>();
            services.AddScoped<ITenantProvisioning, TenantProvisioning>();
            //Repository
            services.AddScoped(typeof(IGenericRepository<,>), typeof(GenericRepository<,>));
            services.AddScoped<IGenerateTableRepository, GenerateTableRepository>();
            services.AddScoped<IOwnersRepository, OwnersRepository>();
            services.AddScoped<IPatientsRepository, PatientsRepository>();
            services.AddScoped<IProductsRepository, ProductsRepository>();
            services.AddScoped<IProductBundlesRepository, ProductBundlesRepository>();
            services.AddScoped<IProductCategoriesRepository, ProductCategoriesRepository>();
            services.AddScoped<IProductDiscountsRepository, ProductDiscountsRepository>();
            services.AddScoped<IProfileRepository, ProfileRepository>();
            services.AddScoped<IServicesRepository, ServicesRepository>();
            services.AddScoped<IAppointmentRepository, AppointmentRepository>();
            services.AddScoped<IAnimalRepository, AnimalRepository>();
            services.AddScoped<IBreedRepository, BreedRepository>();
            services.AddScoped<IPatientsStatisticRepository, PatientsStatisticRepository>();
            services.AddScoped<IOrdersRepository, OrdersRepository>();
            services.AddScoped<IOrdersDetailRepository, OrdersDetailRepository>();
            services.AddScoped<IOrdersPaymentRepository, OrdersPaymentRepository>();
            services.AddScoped<IClinicRepository, ClinicRepository>();
            services.AddScoped<IPaymentMethodRepository, PaymentMethodRepository>();
            services.AddScoped<IMedicalRecordsRepository, MedicalRecordsRepository>();
            services.AddScoped<IMedicalRecordsPrescriptionsRepository, MedicalRecordsPrescriptionsRepository>();
            services.AddScoped<IMedicalRecordsNotesRepository, MedicalRecordsNotesRepository>();
            services.AddScoped<IMedicalRecordsDiagnosesRepository, MedicalRecordsDiagnosesRepository>();
            services.AddScoped<IPrescriptionFrequentsRepository, PrescriptionFrequentsRepository>();
            services.AddScoped<INotificationsRepository, NotificationsRepository>();
            services.AddScoped<IProductStockHistoricalRepository, ProductStockHistoricalRepository>();
            services.AddScoped<IOpnamesRepository, OpnamesRepository>();
            services.AddScoped<IOpnamePatientsRepository, OpnamePatientsRepository>();
            services.AddScoped<IEventLogRepository, EventLogRepository>();
            services.AddScoped<IClinicConfigRepository, ClinicConfigRepository>();
            services.AddScoped<IAppointmentsTypeRepository, AppointmentsTypeRepository>();
            services.AddScoped<IMixedMedicineRepository, MixedMedicineRepository>();
            services.AddScoped<IChartOfAccountsRepository, ChartOfAccountsRepository>();

            //UOW
            services.AddScoped<IUnitOfWork, UnitOfWork>();

            //EmailSender
            services.AddScoped<IEmailSender, EmailSender>();
            services.AddFluentEmail(smtpFromEmail, smtpFromName).AddRazorRenderer()
                .AddSmtpSender(new SmtpClient(smtpHost, smtpPort)
                {
                    UseDefaultCredentials = false,
                    Credentials = new NetworkCredential(smtpUsername, smtpPassword),
                    EnableSsl = true
                });
            return services;
        }
    }
}
