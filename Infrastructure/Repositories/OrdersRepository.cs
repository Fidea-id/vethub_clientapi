using Dapper;
using Domain.Entities.DTOs;
using Domain.Entities.Filters.Clients;
using Domain.Entities.Models.Clients;
using Domain.Entities.Responses.Clients;
using Domain.Entities.Responses.Masters;
using Domain.Interfaces.Clients;
using Infrastructure.Data;
using Infrastructure.Utils;
using System.Data;

namespace Infrastructure.Repositories
{
    public class OrdersRepository : GenericRepository<Orders, OrdersFilter>, IOrdersRepository
    {
        internal const int OrderChildBatchSize = 500;

        public OrdersRepository(IDBFactory context) : base(context)
        {
        }

        public async Task<DashboardOrderResponse> GetOrdersDashboard(string dbName)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                string query = @"SELECT
                COUNT(CASE WHEN Type = 'Incomes' THEN 1 END) AS IncomesTotal,
                COUNT(CASE WHEN Type = 'Expenses' THEN 1 END) AS ExpensesTotal,
                SUM(CASE WHEN Type = 'Incomes' AND Status = 'Paid' THEN TotalPrice ELSE 0 END) AS IncomesAmount,
                SUM(CASE WHEN Type = 'Expenses' AND Status = 'Paid' THEN TotalPrice ELSE 0 END) AS ExpensesAmount
            FROM Orders
            WHERE MONTH(Date) = MONTH(CURRENT_DATE) AND IsActive = 1";
                return await _db.QueryFirstOrDefaultAsync<DashboardOrderResponse>(query);
            }
        }
        public async Task<string> GetLatestCode(string dbName)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                string query = "SELECT OrderNumber FROM Orders Where IsActive = 1 ORDER BY Id DESC";
                return await _db.QueryFirstOrDefaultAsync<string>(query);
            }
        }
        public async Task<DataResultDTO<OrdersResponse>> GetOrdersList(string dbName, OrdersFilter filter)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                var mainTableName = "Orders";
                var joinQuery = "LEFT JOIN Owners ON Orders.ClientId = Owners.Id LEFT JOIN Profile ON Profile.Id = Orders.StaffId";
                var selectColumns = new List<string> { "Orders.*", "Owners.Name as ClientName", "Profile.Name as StaffName" };
                var filterQuery = QueryGenerator.GenerateFilterQuery(filter, mainTableName, joinQuery, selectColumns);
                var queryString = filterQuery.Item1;
                var countQuery = QueryGenerator.GenerateSelectOrCountQuery(filterQuery.Item1, true);
                var countData = await _db.QueryFirstOrDefaultAsync<int>(countQuery, filterQuery.Item2);
                if (filter.Take.HasValue || filter.Skip.HasValue)
                {
                    queryString = QueryGenerator.GenerateFilteredLimitQuery(queryString, filter.Skip, filter.Take);
                }
                var data = await _db.QueryAsync<OrdersResponse>(queryString, filterQuery.Item2);
                var result = new DataResultDTO<OrdersResponse>
                {
                    Data = data,
                    TotalData = countData
                };
                return result;
            }
        }

        public async Task<DataResultDTO<OrderFullResponse>> GetListOrderFull(string dbName, OrderFilterRequest filter)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                var conditions = new List<string>();
                var parameters = new DynamicParameters();

                conditions.Add("o.IsActive = 1");

                var validYear = filter.Year is >= 1 and < 9999;
                var validMonth = filter.Month is >= 1 and <= 12;
                var useYearMonthRange = filter.Month.HasValue && filter.Year.HasValue && validYear && validMonth;
                var useYearRange = !filter.Month.HasValue && filter.Year.HasValue && validYear;

                if (useYearMonthRange)
                {
                    conditions.Add(@"o.Date >= STR_TO_DATE(CONCAT(LPAD(@Year, 4, '0'), '-', LPAD(@Month, 2, '0'), '-01'), '%Y-%m-%d')
                                     AND o.Date < DATE_ADD(STR_TO_DATE(CONCAT(LPAD(@Year, 4, '0'), '-', LPAD(@Month, 2, '0'), '-01'), '%Y-%m-%d'), INTERVAL 1 MONTH)");
                    parameters.Add("Month", filter.Month!.Value);
                    parameters.Add("Year", filter.Year!.Value);
                }
                else if (useYearRange)
                {
                    conditions.Add(@"o.Date >= STR_TO_DATE(CONCAT(LPAD(@Year, 4, '0'), '-01-01'), '%Y-%m-%d')
                                     AND o.Date < DATE_ADD(STR_TO_DATE(CONCAT(LPAD(@Year, 4, '0'), '-01-01'), '%Y-%m-%d'), INTERVAL 1 YEAR)");
                    parameters.Add("Year", filter.Year!.Value);
                }

                if (!useYearMonthRange && filter.Month.HasValue)
                {
                    conditions.Add("MONTH(o.Date) = @Month");
                    parameters.Add("Month", filter.Month.Value);
                }
                if (!useYearMonthRange && !useYearRange && filter.Year.HasValue)
                {
                    conditions.Add("YEAR(o.Date) = @Year");
                    parameters.Add("Year", filter.Year.Value);
                }
                if (!string.IsNullOrEmpty(filter.Type))
                {
                    conditions.Add("o.Type = @Type");
                    parameters.Add("Type", filter.Type);
                }
                if (!string.IsNullOrEmpty(filter.Status))
                {
                    conditions.Add("o.Status = @Status");
                    parameters.Add("Status", filter.Status);
                }
                if (filter.MinPrice.HasValue)
                {
                    conditions.Add("o.TotalPrice >= @MinPrice");
                    parameters.Add("MinPrice", filter.MinPrice.Value);
                }
                if (filter.MaxPrice.HasValue)
                {
                    conditions.Add("o.TotalPrice <= @MaxPrice");
                    parameters.Add("MaxPrice", filter.MaxPrice.Value);
                }

                string whereClause = conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "";

                string countQuery = @"
                    SELECT COUNT(1)
                    FROM Orders o
                    LEFT JOIN Profile p ON o.StaffId = p.Id
                    LEFT JOIN Owners c ON o.ClientId = c.Id" + whereClause;

                int totalCount = await _db.ExecuteScalarAsync<int>(countQuery, parameters);

                int offset = (filter.PageNumber - 1) * filter.PageSize;

                var sortColumn = filter.SortProp?.Trim().ToLowerInvariant() switch
                {
                    "date" => "o.Date",
                    "ordernumber" => "o.OrderNumber",
                    "type" => "o.Type",
                    "totalprice" => "o.TotalPrice",
                    "status" => "o.Status",
                    _ => "o.Date"
                };
                var sortDirection = string.Equals(filter.SortMode, "asc", StringComparison.OrdinalIgnoreCase)
                    ? "ASC"
                    : "DESC";

                string query = $@"
                SELECT
                    o.Id AS Id,
                    o.OrderNumber,
                    o.Date,
                    o.DueDate,
                    o.ClientId,
                    c.Name AS ClientName,
                    o.StaffId,
                    p.Name AS StaffName,
                    o.Type,
                    o.TotalQuantity,
                    o.Status,
                    o.TotalPrice,
                    o.TotalDiscountedPrice,
                    o.TotalDiscount
                FROM Orders o
                LEFT JOIN Profile p ON o.StaffId = p.Id
                LEFT JOIN Owners c ON o.ClientId = c.Id
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}, o.Id {sortDirection}
                LIMIT @Limit OFFSET @Offset;";

                parameters.Add("Limit", filter.PageSize);
                parameters.Add("Offset", offset);

                var results = (await _db.QueryAsync<OrderFullResponse>(query, parameters)).ToList();

                await PopulateOrderChildrenAsync(_db, results);

                var result = new DataResultDTO<OrderFullResponse>
                {
                    Data = results,
                    TotalData = totalCount
                };
                return result;
            }
        }

        public async Task<IEnumerable<OrderFullResponse>> GetListOrderFull(string dbName, bool thisMonth = false)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {

                string query = @"
                SELECT
                    o.Id AS Id,
                    o.OrderNumber,
                    o.Date,
                    o.DueDate,
                    o.ClientId,
                    c.Name AS ClientName,
                    o.StaffId,
                    p.Name AS StaffName,
                    o.Type,
                    o.TotalQuantity,
                    o.Status,
                    o.TotalPrice,
                    o.TotalDiscountedPrice,
                    o.TotalDiscount
                FROM Orders o
                LEFT JOIN Profile p ON o.StaffId = p.Id
                LEFT JOIN Owners c ON o.ClientId = c.Id";
                if (thisMonth)
                {
                    query += " WHERE o.Date >= DATE_FORMAT(CURRENT_DATE(), '%Y-%m-01') AND o.Date < DATE_FORMAT(DATE_ADD(CURRENT_DATE(), INTERVAL 1 MONTH), '%Y-%m-01') AND o.IsActive = 1;";
                }
                else
                {
                    query += " WHERE o.IsActive = 1;";
                }
                var results = (await _db.QueryAsync<OrderFullResponse>(query)).ToList();
                await PopulateOrderChildrenAsync(_db, results);
                return results;
            }
        }

        private static async Task PopulateOrderChildrenAsync(IDbConnection db, IList<OrderFullResponse> orders)
        {
            if (orders.Count == 0)
            {
                return;
            }

            var clinicData = new ClientClinicResponse();
            const string batchedChildrenQuery = @"
                SELECT
                    o.Id AS ParentOrderId,
                    od.Id AS DetailRowId,
                    od.ProductId,
                    pr.Name AS ProductName,
                    od.Quantity AS Quantity,
                    pr.Price AS Price,
                    od.Discount AS Discount,
                    od.DiscountType AS DiscountType,
                    od.TotalPrice AS TotalPrice
                FROM Orders o
                LEFT JOIN OrdersDetail od ON o.Id = od.OrderId
                LEFT JOIN Products pr ON od.ProductId = pr.Id
                WHERE o.Id IN @OrderIds AND o.IsActive = 1
                ORDER BY o.Id ASC, od.Id ASC;

                SELECT
                    o.Id AS ParentOrderId,
                    o.Id AS OrderId,
                    op.PaymentMethodId,
                    pm.Name,
                    op.Date,
                    op.Total,
                    op.Status
                FROM Orders o
                JOIN OrdersPayment op ON o.Id = op.OrderId
                JOIN PaymentMethod pm ON pm.Id = op.PaymentMethodId
                WHERE o.Id IN @OrderIds AND op.Type = @PaymentType AND o.IsActive = 1
                ORDER BY o.Id ASC, op.Date ASC, op.Id ASC;";

            for (var offset = 0; offset < orders.Count; offset += OrderChildBatchSize)
            {
                var batch = orders.Skip(offset).Take(OrderChildBatchSize).ToList();
                var parameters = new { OrderIds = batch.Select(order => order.Id).ToArray(), PaymentType = "Order" };
                using var multi = await db.QueryMultipleAsync(batchedChildrenQuery, parameters);

                var productRows = (await multi.ReadAsync<OrderProductBatchRow>()).ToList();
                var paymentRows = (await multi.ReadAsync<OrderPaymentBatchRow>()).ToList();

                MapOrderChildren(batch, productRows, paymentRows, clinicData);
            }
        }

        internal static void MapOrderChildren(
            IList<OrderFullResponse> orders,
            IReadOnlyCollection<OrderProductBatchRow> productRows,
            IReadOnlyCollection<OrderPaymentBatchRow> paymentRows,
            ClientClinicResponse clinicData)
        {
            var productsByOrder = productRows
                    .GroupBy(row => row.ParentOrderId)
                    .ToDictionary(
                        group => group.Key,
                        group => (IEnumerable<OrdersDetailResponse>)group.Select(row => new OrdersDetailResponse
                        {
                            ProductId = row.ProductId,
                            ProductName = row.ProductName!,
                            Quantity = row.Quantity,
                            Price = row.Price,
                            Discount = row.Discount,
                            DiscountType = row.DiscountType,
                            TotalPrice = row.TotalPrice
                        }).ToList());

            var paymentsByOrder = paymentRows
                    .GroupBy(row => row.ParentOrderId)
                    .ToDictionary(
                        group => group.Key,
                        group => (IEnumerable<OrdersPaymentResponse>)group.Select(row => new OrdersPaymentResponse
                        {
                            OrderId = row.OrderId,
                            PaymentMethodId = row.PaymentMethodId,
                            Name = row.Name!,
                            Date = row.Date,
                            Total = row.Total,
                            Status = row.Status!
                        }).ToList());

            foreach (var order in orders)
            {
                order.OrderProducts = productsByOrder.TryGetValue(order.Id, out var products)
                    ? products
                    : Array.Empty<OrdersDetailResponse>();
                order.OrderPayments = paymentsByOrder.TryGetValue(order.Id, out var payments)
                    ? payments
                    : Array.Empty<OrdersPaymentResponse>();
                order.ClinicData = clinicData;
            }
        }

        public async Task<OrderFullResponse> GetOrderFull(string dbName, int id)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                const string query = @"
                SELECT
                    o.Id AS Id,
                    o.OrderNumber,
                    o.Date,
                    o.DueDate,
                    o.ClientId,
                    c.Name AS ClientName,
                    o.StaffId,
                    p.Name AS StaffName,
                    o.TotalQuantity,
                    o.Type,
                    o.Status,
                    o.TotalPrice,
                    o.TotalDiscountedPrice,
                    o.TotalDiscount
                FROM Orders o
                LEFT JOIN Profile p ON o.StaffId = p.Id
                LEFT JOIN Owners c ON o.ClientId = c.Id
                WHERE o.Id = @OrderId AND o.IsActive = 1";
                var results = await _db.QueryFirstAsync<OrderFullResponse>(query, new { OrderId = id });

                const string clinicQuery = @"
                SELECT 
                    Id,
                    Name,
                    Email,
                    Logo,
                    Address,
                    City,
                    State,
                    Description,
                    PhoneNumber,
                    WebUrl,
                    MapUrl
                FROM
                    Clinics";
                var clinicData = await _db.QueryFirstAsync<ClientClinicResponse>(clinicQuery);

                const string productsQuery = @"
                SELECT
                 od.ProductId,
                 pr.Name AS ProductName,
                 od.Quantity AS Quantity,
                 pr.Price AS Price,
                 od.Discount AS Discount,
                 od.DiscountType AS DiscountType,
                 od.TotalPrice AS TotalPrice
                FROM Orders o
                LEFT JOIN OrdersDetail od ON o.Id = od.OrderId
                LEFT JOIN Products pr ON od.ProductId = pr.Id
                WHERE o.Id = @OrderId AND o.IsActive = 1
                ORDER BY od.Id ASC";
                results.OrderProducts = await _db.QueryAsync<OrdersDetailResponse>(productsQuery, new { OrderId = id });

                const string paymentQuery = @"
                SELECT
                    o.Id AS OrderId,
                    op.PaymentMethodId,
                    pm.Name,
                    op.Date,
                    op.Total,
                    op.Status
                FROM Orders o
                JOIN OrdersPayment op ON o.Id = op.OrderId
                JOIN PaymentMethod pm ON pm.Id = op.PaymentMethodId
                WHERE o.Id = @OrderId AND op.Type = @PaymentType AND o.IsActive = 1
                ORDER BY op.Date ASC, op.Id ASC";
                results.OrderPayments = await _db.QueryAsync<OrdersPaymentResponse>(paymentQuery, new { OrderId = id, PaymentType = "Order" });
                results.ClinicData = clinicData;
                return results;
            }
        }

        public async Task<CardDashboard> CountInvoiceToCard(string dbName, string query)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                var filter = "";
                if (!string.IsNullOrEmpty(query))
                {
                    filter = $"And {query}";
                }

                var queryOrder = $"SELECT COUNT(Id) AS `TotalAll`, COUNT(Id) AS `Total` FROM Orders WHERE `Status` = 'Paid' AND `IsActive` = 1 AND `Type` = 'Incomes' {filter}";
                var queryAppointment = $"SELECT COUNT(Id) AS `TotalAll`, COUNT(Id) AS `Total` FROM Appointments WHERE `StatusId` = 6 AND `IsActive` = 1 {filter}";

                var resultQuery = $"SELECT SUM(TotalAll) AS `TotalAll`, SUM(Total) AS `Total` FROM ({queryOrder} UNION ALL {queryAppointment}) AS CombinedCounts;";
                return await _db.QueryFirstAsync<CardDashboard>(resultQuery);
            }
        }

        public async Task<IEnumerable<MonthlyDataChart>> GetTotalOrderSales(string dbName, string dateFilter)
        {
            using (var _db = _dbFactory.GetDbConnection(dbName))
            {
                var filterQuery = "YEAR(CreatedAt) = YEAR(CURRENT_DATE()) AND CreatedAt <= CURRENT_DATE()";
                if (dateFilter != null)
                {
                    filterQuery = dateFilter;
                }
                string query = @"SELECT
                                DATE_FORMAT(CreatedAt, '%d') AS Date,
                                DATE_FORMAT(CreatedAt, '%m') AS Month,
                                DATE_FORMAT(CreatedAt, '%Y') AS Year,
                                SUM(TotalPrice) AS Total
                            FROM
                                Orders
                            WHERE Type = 'Incomes' AND `Status` = 'Paid' AND `IsActive` = 1 AND 
            ";
                query += filterQuery;
                query += " GROUP BY DATE_FORMAT(CreatedAt, '%d'), DATE_FORMAT(CreatedAt, '%m'), DATE_FORMAT(CreatedAt, '%Y') ORDER BY Date, Year, Month;";
                return await _db.QueryAsync<MonthlyDataChart>(query);
            }
        }
    }

    internal sealed class OrderProductBatchRow
    {
        public int ParentOrderId { get; set; }
        public int? DetailRowId { get; set; }
        public int ProductId { get; set; }
        public string? ProductName { get; set; }
        public double Quantity { get; set; }
        public double Price { get; set; }
        public double? Discount { get; set; }
        public string? DiscountType { get; set; }
        public double TotalPrice { get; set; }
    }

    internal sealed class OrderPaymentBatchRow
    {
        public int ParentOrderId { get; set; }
        public int OrderId { get; set; }
        public int PaymentMethodId { get; set; }
        public string? Name { get; set; }
        public DateTime Date { get; set; }
        public double Total { get; set; }
        public string? Status { get; set; }
    }
}
