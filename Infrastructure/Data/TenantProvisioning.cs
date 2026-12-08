using Dapper;
using DevExpress.Xpo;
using DevExpress.Xpo.DB;
using DevExpress.Xpo.Metadata;
using Domain.Entities.Models.Clients.XPO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;

namespace Infrastructure.Data
{
    public interface ITenantProvisioning
    {
        Task ProvisionTenantAsync(string dbName);
    }
    public class TenantProvisioning : ITenantProvisioning
    {
        private readonly IDBFactory _dbFactory;
        private readonly ILogger<TenantProvisioning> _logger;
        private readonly IHostEnvironment _environment;

        public TenantProvisioning(IDBFactory dbFactory, ILogger<TenantProvisioning> logger, IHostEnvironment environment)
        {
            _dbFactory = dbFactory;
            _logger = logger;
            _environment = environment;
        }

        public async Task ProvisionTenantAsync(string dbName)
        {
            var stopwatch = Stopwatch.StartNew();
            const string provider = "MySql";
            const string operation = "TenantSchemaProvisioning";
            _logger.LogInformation(
                "Tenant provisioning started. Database {DatabaseName}, Provider {Provider}, Environment {Environment}, Operation {Operation}, Status {Status}",
                dbName, provider, _environment.EnvironmentName, operation, "Started");
            try
            {
            // Step 1: Buat DB kalau belum ada
            using (var masterConnection = _dbFactory.GetMasterDbConnection())
            {
                var dbExists = await masterConnection.ExecuteScalarAsync<string>(
                    "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = @dbName",
                    new { dbName }
                );

                if (dbExists == null)
                {
                    _logger.LogInformation(
                        "Creating tenant database. Database {DatabaseName}, Provider {Provider}, Environment {Environment}, Operation {Operation}, Status {Status}",
                        dbName, provider, _environment.EnvironmentName, operation, "CreatingDatabase");
                    await masterConnection.ExecuteAsync($"CREATE DATABASE `{dbName}`;");
                }
            }

            // Step 2: Jalankan XPO untuk create / update schema
            AutoCreateDB(dbName);
            stopwatch.Stop();
            _logger.LogInformation(
                "Tenant provisioning completed. Database {DatabaseName}, Provider {Provider}, Environment {Environment}, Operation {Operation}, Status {Status}, DurationMs {DurationMs}",
                dbName, provider, _environment.EnvironmentName, operation, "Succeeded", stopwatch.ElapsedMilliseconds);
            }
            catch (Exception exception)
            {
                stopwatch.Stop();
                _logger.LogError(
                    "Tenant provisioning failed. Database {DatabaseName}, Provider {Provider}, Environment {Environment}, Operation {Operation}, Status {Status}, DurationMs {DurationMs}, ExceptionType {ExceptionType}",
                    dbName, provider, _environment.EnvironmentName, operation, "Failed", stopwatch.ElapsedMilliseconds, exception.GetType().Name);
                throw;
            }
        }

        private void AutoCreateDB(string dbName)
        {
            string rawConn = _dbFactory.GetConnectionString(dbName);
            var entityTypes = new List<Type>
            {
                typeof(SchemaVersionXPO),
                typeof(ProfileXPO),
                typeof(ServicesXPO),
                typeof(AnimalsXPO),
                typeof(BreedsXPO),
                typeof(OwnersXPO),
                typeof(PatientsXPO),
                typeof(ProductsXPO),
                typeof(ProductStocksXPO),
                typeof(ProductBundlesXPO),
                typeof(ProductDiscountsXPO),
                typeof(ProductCategoriesXPO),
                typeof(AppointmentsXPO),
                typeof(AppointmentsActivityXPO),
                typeof(AppointmentsStatusXPO),
                typeof(PatientsStatisticXPO),
                typeof(DiagnosesXPO),
                typeof(OrdersXPO),
                typeof(OrdersDetailXPO),
                typeof(OrdersPaymentXPO),
                typeof(ClinicsXPO),
                typeof(PaymentMethodXPO),
                typeof(MedicalRecordsXPO),
                typeof(MedicalRecordsDiagnosesXPO),
                typeof(MedicalRecordsNotesXPO),
                typeof(MedicalRecordsPrescriptionsXPO),
                typeof(PrescriptionFrequentsXPO),
                typeof(NotificationsXPO),
                typeof(ProductStockHistoricalXPO),
                typeof(OpnamePatientsXPO),
                typeof(OpnamesXPO),
                typeof(EventLogsXPO),
                typeof(ClinicConfigXPO),
                typeof(AppointmentsTypeXPO),
                typeof(MixedMedicineCompositionXPO),
                typeof(MixedMedicineXPO),
                typeof(ChartOfAccountsXPO),
                typeof(JournalEntriesXPO),
                typeof(FinancialTransactionsXPO),
                // Add more model types here
            };

            string xpoConn = $"XpoProvider=MySql;{rawConn}";

            // Tunggu 0.5–1 detik untuk memastikan DB siap setelah CREATE DATABASE
            Thread.Sleep(800);

            XPDictionary dict = new ReflectionDictionary();
            using var dataLayer = XpoDefault.GetDataLayer(xpoConn, dict, AutoCreateOption.DatabaseAndSchema);
            dataLayer.UpdateSchema(false, dict.CollectClassInfos(entityTypes));
        }
    }
}
