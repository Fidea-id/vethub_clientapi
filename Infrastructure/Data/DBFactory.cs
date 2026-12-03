using Infrastructure.Utils;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using System.Data;

namespace Infrastructure.Data
{
    public interface IDBFactory
    {
        IDbConnection GetDbConnection(string dbName);
        IDbConnection GetMasterDbConnection();
        string GetConnectionString(string dbName);
        //Dictionary<string, IDbConnection> GetConnectionCache();
    }

    public class DBFactory : IDBFactory
    {
        private readonly string _tenantConnectionString;
        private readonly string _masterConnectionString;

        public DBFactory(IConfiguration configuration)
        {
            _tenantConnectionString = configuration.GetConnectionString("TenantDb")
                ?? throw new InvalidOperationException("ConnectionStrings:TenantDb must be configured.");
            _masterConnectionString = configuration.GetConnectionString("MasterDb")
                ?? throw new InvalidOperationException("ConnectionStrings:MasterDb must be configured.");
        }

        public IDbConnection GetDbConnection(string dbName)
        {
            var connectionString = BuildTenantConnectionString(dbName, 25, 60);

            var connection = new MySqlConnection(connectionString);
            connection.Open();
            return connection;
        }

        public IDbConnection GetMasterDbConnection()
        {
            var builder = new MySqlConnectionStringBuilder(_masterConnectionString)
            {
                Pooling = true,
                MinimumPoolSize = 0,
                MaximumPoolSize = 10,
                ConnectionTimeout = 60
            };

            var connection = new MySqlConnection(builder.ConnectionString);
            connection.Open();
            return connection;
        }


        //private bool DatabaseExists(string dbName, IDbConnection connection)
        //{
        //    string query = $"SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = '{dbName}';";
        //    var result = connection.ExecuteScalar<string>(query) != null;
        //    return result;
        //}

        //private void CreateDatabase(string dbName, IDbConnection connection)
        //{
        //    string createDbQuery = $"CREATE DATABASE `{dbName}`;";
        //    connection.Execute(createDbQuery);
        //}

        public string GetConnectionString(string dbName)
        {
            return BuildTenantConnectionString(dbName, 50, 30);
        }

        private string BuildTenantConnectionString(string dbName, uint maximumPoolSize, uint connectionTimeout)
        {
            if (string.IsNullOrWhiteSpace(dbName))
            {
                throw new ArgumentException("Database name is required.", nameof(dbName));
            }

            var builder = new MySqlConnectionStringBuilder(_tenantConnectionString)
            {
                Database = dbName,
                Pooling = true,
                MinimumPoolSize = 0,
                MaximumPoolSize = maximumPoolSize,
                ConnectionTimeout = connectionTimeout
            };

            return builder.ConnectionString;
        }
    }
}

