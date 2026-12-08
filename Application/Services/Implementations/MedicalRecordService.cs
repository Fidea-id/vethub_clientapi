using Application.Services.Contracts;
using Application.Utils;
using Domain.Entities;
using Domain.Entities.DTOs;
using Domain.Entities.DTOs.Clients;
using Domain.Entities.Filters;
using Domain.Entities.Filters.Clients;
using Domain.Entities.Models.Clients;
using Domain.Entities.Requests.Clients;
using Domain.Entities.Responses.Clients;
using Domain.Interfaces;
using Domain.Interfaces.Clients;
using Domain.Utils;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Application.Services.Implementations
{
    public class MedicalRecordService : GenericService<MedicalRecords, MedicalRecordsRequest, MedicalRecordsResponse, MedicalRecordsFilter>, IMedicalRecordService
    {
        private readonly IEmailSender _emailsender;
        private readonly ILogger<MedicalRecordService> _logger;
        private readonly IFinancialService _financialService;
        public MedicalRecordService(IUnitOfWork unitOfWork, IGenericRepository<MedicalRecords, MedicalRecordsFilter> repository,
            ILoggerFactory loggerFactory, ICurrentUserService currentUser, IEmailSender emailSender, IFinancialService financialService)
        : base(unitOfWork, repository, currentUser)
        {
            _logger = loggerFactory.CreateLogger<MedicalRecordService>();
            _emailsender = emailSender;
            _financialService = financialService;
        }

        private static List<MedicalRecordsPrescriptionsRequest> RequirePrescriptionData(
            IEnumerable<MedicalRecordsPrescriptionsRequest>? prescriptions)
        {
            if (prescriptions == null)
            {
                throw new ArgumentException("At least one prescription is required.", nameof(prescriptions));
            }

            var prescriptionItems = prescriptions.ToList();
            if (prescriptionItems.Count == 0)
            {
                throw new ArgumentException("At least one prescription is required.", nameof(prescriptions));
            }

            if (prescriptionItems.Any(item => item == null
                || string.IsNullOrWhiteSpace(item.ProductName)
                || string.IsNullOrWhiteSpace(item.Type)))
            {
                throw new ArgumentException("Every prescription must contain ProductName and Type.", nameof(prescriptions));
            }

            foreach (var item in prescriptionItems)
            {
                if (!double.IsFinite(item.Price) || !double.IsFinite(item.Quantity)
                    || item.Price < 0 || item.Quantity < 0)
                {
                    throw new ArgumentException("Prescription price and quantity must be finite non-negative numbers.", nameof(prescriptions));
                }

                // Treat the server-side unit price and quantity as the source of the line total.
                // The browser also calculates totals as price * quantity for Product, Recipe and Service.
                item.Total = Math.Round(item.Price * item.Quantity, 2, MidpointRounding.AwayFromZero);
            }

            return prescriptionItems;
        }

        private async Task<(MedicalRecords MedicalRecord, double GrossTotal, double NetTotal, IEnumerable<OrdersPayment> PaidPayments)> GetBillingSnapshotAsync(string dbName, int medicalRecordId)
        {
            var medicalRecord = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, medicalRecordId);
            if (medicalRecord == null) throw new Exception("MedicalRecord not found");

            var appointment = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecord.AppointmentId);
            var services = appointment != null
                ? await _unitOfWork.ServicesRepository.GetById(dbName, appointment.ServiceId)
                : null;
            var prescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, medicalRecord.Id);
            var paidPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecord.Id, "MedicalRecord");

            var grossTotal = (services?.Price ?? 0) + (prescriptions?.Sum(x => x.Total) ?? 0);
            var netTotal = ApplyMedicalRecordBillingTotals(medicalRecord, grossTotal);

            return (medicalRecord, grossTotal, netTotal, paidPayments);
        }

        private static string NormalizeDiscountMethod(string? discountMethod)
        {
            if (string.IsNullOrWhiteSpace(discountMethod)) return "none";
            return discountMethod.Trim().ToLowerInvariant();
        }

        private static double ApplyMedicalRecordBillingTotals(MedicalRecords medicalRecord, double grossTotal)
        {
            if (!double.IsFinite(grossTotal) || grossTotal < 0)
            {
                throw new InvalidOperationException("Medical record total is invalid.");
            }

            var method = NormalizeDiscountMethod(medicalRecord.DiscountMethod);
            double discountTotal;

            if (method == "percentage")
            {
                var discountValue = medicalRecord.DiscountValue ?? 0;
                if (!double.IsFinite(discountValue) || discountValue < 0 || discountValue > 100)
                {
                    throw new InvalidOperationException("Stored percentage discount is invalid.");
                }

                discountTotal = Math.Round(grossTotal * discountValue / 100, 2, MidpointRounding.AwayFromZero);
            }
            else if (method == "price")
            {
                discountTotal = medicalRecord.DiscountValue ?? medicalRecord.DiscountTotal ?? 0;
            }
            else if (method == "none")
            {
                // Preserve fixed discounts created by older records that have no DiscountMethod.
                discountTotal = string.IsNullOrWhiteSpace(medicalRecord.DiscountMethod)
                    ? medicalRecord.DiscountTotal ?? 0
                    : 0;
            }
            else
            {
                throw new InvalidOperationException("Stored discount method is invalid.");
            }

            if (!double.IsFinite(discountTotal) || discountTotal < 0 || discountTotal > grossTotal)
            {
                throw new InvalidOperationException("Discount cannot exceed the updated medical record total.");
            }

            var netTotal = Math.Round(grossTotal - discountTotal, 2, MidpointRounding.AwayFromZero);
            medicalRecord.Total = grossTotal;
            medicalRecord.DiscountTotal = discountTotal > 0 ? discountTotal : null;
            medicalRecord.TotalDiscounted = discountTotal > 0 ? netTotal : null;
            return netTotal;
        }

        private static string ResolvePaymentStatus(double totalPaid, double netTotal)
        {
            if (totalPaid <= 0)
            {
                return "Unpaid";
            }

            if (totalPaid < netTotal)
            {
                return "Paid Less";
            }

            return "Paid";
        }

        private async Task UpdateMedicalRecordPaymentStateAsync(
            string dbName,
            MedicalRecords medicalRecord,
            double grossTotal,
            double netTotal,
            double totalPaid,
            int? paymentMethodId,
            bool canCreateJournal)
        {
            var previousStatus = medicalRecord.PaymentStatus;
            medicalRecord.Total = grossTotal;
            medicalRecord.PaymentStatus = ResolvePaymentStatus(totalPaid, netTotal);

            FormatUtil.SetDateBaseEntity<MedicalRecords>(medicalRecord, true);
            await _unitOfWork.MedicalRecordsRepository.Update(dbName, medicalRecord);

            if (canCreateJournal && previousStatus != "Paid" && medicalRecord.PaymentStatus == "Paid")
            {
                string? paymentMethodName = null;
                if (paymentMethodId.HasValue && paymentMethodId.Value > 0)
                {
                    var paymentMethod = await _unitOfWork.PaymentMethodRepository.GetById(dbName, paymentMethodId.Value);
                    paymentMethodName = paymentMethod?.Name;
                }

                await _financialService.CreateIncomeJournalAsync(
                    dbName,
                    medicalRecord.Code,
                    netTotal,
                    $"Income from Medical Record {medicalRecord.Code}",
                    paymentMethodName);
            }
        }

        public async Task<DataResultDTO<MedicalRecordsHistoryResponse>> GetMedicalRecordHistory(int medId, string dbName)
        {
            var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, medId);
            if (medicalRecords == null) throw new Exception("Medical records not found");

            var historical = await _unitOfWork.EventLogRepository.GetEventLogByObjectId(dbName, medId, "MedicalRecordsDetailResponse", "PostAllMedicalRecords");
            var result = new List<MedicalRecordsHistoryResponse>();
            foreach (var item in historical.Data)
            {
                var convMedHistory = JsonConvert.DeserializeObject<MedicalRecordsDetailResponse>(item.Detail);
                var newMedHistory = new MedicalRecordsHistoryResponse()
                {
                    Date = item.CreatedAt,
                    Detail = convMedHistory
                };
                result.Add(newMedHistory);
            }
            if (result.Count > 0)
            {
                result.RemoveAt(result.Count - 1);
            }
            return new DataResultDTO<MedicalRecordsHistoryResponse> { Data = result, TotalData = result.Count() };
        }

        public async Task<MedicalRecordsDetailResponse> GetDetailMedicalRecords(int id, string dbName, string flag = null)
        {
            var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, id);
            if (medicalRecords == null)
            {
                return new MedicalRecordsDetailResponse
                {
                    Id = id,
                    Prescriptions = Enumerable.Empty<MedicalRecordsPrescriptions>(),
                    Diagnoses = Enumerable.Empty<MedicalRecordsDiagnoses>(),
                    Notes = Enumerable.Empty<MedicalRecordsNotes>(),
                    StatusPayment = "Unpaid",
                    PaymentMethod = "No Payment Yet"
                };
            }
            var appointments = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecords.AppointmentId);

            //TODO: coba cek comment ini
            if (appointments == null)
            {
                return new MedicalRecordsDetailResponse
                {
                    Id = medicalRecords.Id,
                    Code = medicalRecords.Code,
                    StartDate = medicalRecords.StartDate,
                    EndDate = medicalRecords.EndDate ?? DateTime.MinValue,
                    TotalPrice = medicalRecords.Total,
                    TotalPaid = 0,
                    DiscountMethod = medicalRecords.DiscountMethod,
                    DiscountValue = medicalRecords.DiscountValue,
                    DiscountTotal = medicalRecords.DiscountTotal,
                    TotalDiscounted = medicalRecords.TotalDiscounted,
                    Prescriptions = Enumerable.Empty<MedicalRecordsPrescriptions>(),
                    Diagnoses = Enumerable.Empty<MedicalRecordsDiagnoses>(),
                    Notes = Enumerable.Empty<MedicalRecordsNotes>(),
                    StatusPayment = "Unpaid",
                    PaymentMethod = "No Payment Yet"
                };
            }
            var services = await _unitOfWork.ServicesRepository.GetById(dbName, appointments.ServiceId);
            var staff = await _unitOfWork.ProfileRepository.GetById(dbName, medicalRecords.StaffId);
            var patient = await _unitOfWork.PatientsRepository.GetById(dbName, medicalRecords.PatientId);
            var owner = patient != null ? await _unitOfWork.OwnersRepository.GetById(dbName, patient.OwnersId) : null;
            IEnumerable<MedicalRecordsNotes> notes = null;
            if (flag != "no_notes")
            {
                notes = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);
            }
            var diagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);
            var presciptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);
            var lastPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecords.Id, "MedicalRecord");
            var totalLastPayment = lastPayments.Sum(x => x.Total);
            var prescriptionTotal = presciptions?.Sum(x => x.Total) ?? 0;
            var baseTotal = services?.Price ?? 0;
            var recalculatedTotal = baseTotal + prescriptionTotal;
            var netTotal = medicalRecords.TotalDiscounted ?? (recalculatedTotal - (medicalRecords.DiscountTotal ?? 0));
            string statusPayment = ResolvePaymentStatus(totalLastPayment, netTotal);

            var opnamePatients = await _unitOfWork.OpnamePatientsRepository.GetByMedId(dbName, medicalRecords.Id);
            var dataOpnamePatients = opnamePatients.Data.FirstOrDefault();

            var opnameDetail = new OpnameDetailResponse();
            if (dataOpnamePatients != null)
            {
                var dataOpname = await _unitOfWork.OpnamesRepository.GetById(dbName, dataOpnamePatients.OpnameId);
                var _opnameDetail = new OpnameDetailResponse()
                {
                    OpnameName = dataOpname.Name,
                    StartTime = dataOpnamePatients.StartTime,
                    EstimatedDays = dataOpnamePatients.EstimateDays,
                    EndTime = dataOpnamePatients.EndTime,
                    OpnameId = dataOpnamePatients.OpnameId,
                    OpnamePatientsId = dataOpnamePatients.Id,
                    Price = dataOpnamePatients.Price,
                    Status = dataOpnamePatients.Status,
                    TotalPrice = dataOpnamePatients.TotalPrice
                };

                opnameDetail = _opnameDetail;
            }

            var response = new MedicalRecordsDetailResponse
            {
                Id = medicalRecords.Id,
                Code = medicalRecords.Code,
                Appointments = appointments,
                Patients = patient,
                Services = services,
                Owners = owner,
                Staff = staff,
                StartDate = medicalRecords.StartDate,
                DiscountMethod = medicalRecords.DiscountMethod,
                DiscountValue = medicalRecords.DiscountValue,
                DiscountTotal = medicalRecords.DiscountTotal,
                TotalDiscounted = medicalRecords.TotalDiscounted,
                EndDate = medicalRecords.EndDate ?? DateTime.MinValue,
                TotalPrice = recalculatedTotal,
                TotalPaid = totalLastPayment,
                Prescriptions = presciptions ?? Enumerable.Empty<MedicalRecordsPrescriptions>(),
                Diagnoses = diagnoses ?? Enumerable.Empty<MedicalRecordsDiagnoses>(),
                StatusPayment = statusPayment,
                Notes = notes ?? Enumerable.Empty<MedicalRecordsNotes>(),
                OpnameDetail = opnameDetail
            };
            return response;
        }

        public async Task<MedicalRecordsDetailResponse> GetDetailMedicalRecordsV2(int id, string dbName, string flag = null)
        {
            return await _unitOfWork.MedicalRecordsRepository.GetDetailById(dbName, id, flag);
        }

        public async Task<PharmacyMedicalRecordDetailResponse> GetPharmacyDetailMedicalRecords(int id, string dbName)
        {
            return await _unitOfWork.MedicalRecordsRepository.GetPharmacyDetailById(dbName, id);
        }

        public async Task<DataResultDTO<MedicalRecordsDetailResponse>> GetDetailMedicalRecordsV2List(string dbName, string flag = null)
        {
            var data = await _unitOfWork.MedicalRecordsRepository.GetDetailList(dbName, flag);
            return new DataResultDTO<MedicalRecordsDetailResponse> { Data = data, TotalData = data.Count() };
        }

        public async Task<MedicalRecordsMinResponse> GetMinMedicalRecords(int id, string dbName)
        {
            var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, id);
            var diagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);
            var presciptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);

            var diagnoseTextList = new List<string>();
            var presciptionTextList = new List<string>();
            var serviceTextList = new List<string>();

            foreach (var diagnose in diagnoses)
            {
                var text = $"{diagnose.Diagnose}({diagnose.Prognose})";
                diagnoseTextList.Add(text);
            }

            foreach (var presciption in presciptions)
            {
                if (presciption.Type == "Product")
                {
                    var text = $"{presciption.ProductName}({presciption.PrescriptionFrequency})";
                    presciptionTextList.Add(text);
                }
                else
                {
                    var text = $"{presciption.ProductName}({presciption.PrescriptionFrequency})";
                    serviceTextList.Add(text);
                }
            }

            var lastPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecords.Id, "MedicalRecord");
            var totalLastPayment = lastPayments.Sum(x => x.Total);
            string statusPayment = "Paid";
            if (lastPayments.Count() < 1)
            {
                statusPayment = "Unpaid";
            }
            else if (totalLastPayment < medicalRecords.Total)
            {
                statusPayment = "Paid Less";
            }

            var response = new MedicalRecordsMinResponse
            {
                Id = medicalRecords.Id,
                Code = medicalRecords.Code,
                Prescriptions = string.Join(",", presciptionTextList),
                Diagnoses = string.Join(",", diagnoseTextList),
                StatusPayment = statusPayment,
                Services = string.Join(",", serviceTextList)
            };
            return response;
        }

        public async Task<DataResultDTO<BookingHistoryResponse>> GetBookingHistoryByOwner(int ownerId, string dbName)
        {
            var data = await _unitOfWork.AppointmentRepository.GetBookingHistoryOwner(dbName, ownerId);
            if (data.Count() > 0)
            {
                foreach (var item in data)
                {
                    var diagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, item.MedicalRecordsId);
                    item.Diagnoses = diagnoses;
                }
            }
            return new DataResultDTO<BookingHistoryResponse> { Data = data, TotalData = data.Count() };
        }

        public async Task<DataResultDTO<BookingHistoryResponse>> GetBookingHistoryByPatient(int patientId, string dbName)
        {
            var data = await _unitOfWork.AppointmentRepository.GetBookingHistoryPatient(dbName, patientId);
            if (data.Count() > 0)
            {
                foreach (var item in data)
                {
                    var diagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, item.MedicalRecordsId);
                    item.Diagnoses = diagnoses;
                }
            }
            return new DataResultDTO<BookingHistoryResponse> { Data = data, TotalData = data.Count() };
        }

        public async Task<IEnumerable<MedicalRecordsPrescriptions>> EditMedicalRecordPrescription(int medicalRecordId, IEnumerable<MedicalRecordsPrescriptionsRequest> request, string dbName)
        {
            var console = "";
            var stage = "initialize";
            try
            {
                request = RequirePrescriptionData(request);
                if (request.Count() > 0)
                {
                    var currentUserId = await _currentUser.UserId;
                stage = "before_primary_save";
                _logger.LogInformation("[PHARMACY_UPDATE] Stage=before_primary_save Tenant={Tenant} MedicalRecordId={MedicalRecordId}", dbName, medicalRecordId);
                var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, medicalRecordId);
                if (medicalRecords == null)
                {
                    throw new Exception("MedicalRecord not found");
                }
                var appointment = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecords.AppointmentId);
                var service = appointment != null
                    ? await _unitOfWork.ServicesRepository.GetById(dbName, appointment.ServiceId)
                    : null;
                var servicePrice = service?.Price ?? 0;
                var medicalRecordsPrescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, medicalRecordId);
                var paidPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecordId, "MedicalRecord");
                var totalPaid = paidPayments.Sum(x => x.Total);
                var currentGrossTotal = servicePrice + medicalRecordsPrescriptions.Sum(x => x.Total);
                var currentNetTotal = ApplyMedicalRecordBillingTotals(medicalRecords, currentGrossTotal);
                if (totalPaid > 0 && totalPaid + 0.01 >= currentNetTotal)
                {
                    throw new InvalidOperationException("Prescriptions cannot be changed after the medical record is fully paid.");
                }

                var totalNow = servicePrice + request.Sum(x => x.Total);
                var netTotal = ApplyMedicalRecordBillingTotals(medicalRecords, totalNow);
                if (netTotal + 0.01 < totalPaid)
                {
                    throw new InvalidOperationException("Updated medical record total cannot be less than payments already received.");
                }
                    if (medicalRecordsPrescriptions.Count() > 0)
                    {
                        foreach (var pItem in medicalRecordsPrescriptions)
                        {
                            pItem.Price = StockUtil.SafeParseDouble(pItem.Price);
                            pItem.Quantity = StockUtil.SafeParseDouble(pItem.Quantity);
                            pItem.Total = StockUtil.SafeParseDouble(pItem.Total);
                            console = $"Id:{pItem.Id}, Price : {pItem.Price}, Quantity : {pItem.Quantity}, Total : {pItem.Total}";
                            // **Step 1: Kembalikan stok untuk prescription yang akan dihapus**
                            if (pItem.Type == "Product")
                            {
                                var productStock = await _unitOfWork.ProductStockRepository.WhereFirstQuery(dbName, $"ProductId = {pItem.ProductId}");
                                var tuple = StockUtil.CalculateProductStockPlusVolume(productStock, pItem.Quantity);
                                tuple.Item2.Type = "Reserve Stock";
                                tuple.Item2.ProfileId = medicalRecords.StaffId;

                                FormatUtil.SetIsActive<ProductStockHistorical>(tuple.Item2, true);
                                FormatUtil.SetDateBaseEntity<ProductStockHistorical>(tuple.Item2);

                                await _unitOfWork.ProductStockRepository.Update(dbName, tuple.Item1);
                                await _unitOfWork.ProductStockHistoricalRepository.Add(dbName, tuple.Item2);
                            }

                            // **Step 2: Hapus prescription lama**
                            await _unitOfWork.MedicalRecordsPrescriptionsRepository.Remove(dbName, pItem.Id);
                        }
                    }
                    var prescriptionData = new List<MedicalRecordsPrescriptions>();

                    foreach (var pItem in request)
                    {
                        //trim all string
                        FormatUtil.TrimObjectProperties(pItem);
                        var entity = Mapping.Mapper.Map<MedicalRecordsPrescriptions>(pItem);
                        FormatUtil.SetIsActive<MedicalRecordsPrescriptions>(entity, true);
                        FormatUtil.SetDateBaseEntity<MedicalRecordsPrescriptions>(entity);
                        entity.MedicalRecordsId = medicalRecords.Id;
                        entity.Price = StockUtil.SafeParseDouble(entity.Price);
                        entity.Quantity = StockUtil.SafeParseDouble(entity.Quantity);
                        entity.Total = StockUtil.SafeParseDouble(entity.Total);
                        console = $"Price : {entity.Price}, Quantity : {entity.Quantity}, Total : {entity.Total}";
                        var newId = await _unitOfWork.MedicalRecordsPrescriptionsRepository.Add(dbName, entity);
                        if (newId <= 0)
                        {
                            throw new InvalidOperationException($"Prescription insert returned an invalid id for medical record {medicalRecordId}.");
                        }
                        entity.Id = newId;
                        prescriptionData.Add(entity);

                        // **Step 3: Tambahkan prescription baru & kurangi stoknya**
                        if (pItem.Type == "Product")
                        {
                            var productStock = await _unitOfWork.ProductStockRepository.WhereFirstQuery(dbName, $"ProductId = {pItem.ProductId}");
                            var tuple = StockUtil.CalculateProductStockMinVolume(productStock, pItem.Quantity);
                            tuple.Item2.Type = "Update Prescription";
                            tuple.Item2.ProfileId = medicalRecords.StaffId;

                            FormatUtil.SetIsActive<ProductStockHistorical>(tuple.Item2, true);
                            FormatUtil.SetDateBaseEntity<ProductStockHistorical>(tuple.Item2);

                            await _unitOfWork.ProductStockRepository.Update(dbName, tuple.Item1);
                            await _unitOfWork.ProductStockHistoricalRepository.Add(dbName, tuple.Item2);
                        }
                    }

                    var savedPrescriptionCount = (await _unitOfWork.MedicalRecordsPrescriptionsRepository
                        .GetByMedicalRecordId(dbName, medicalRecordId)).Count();
                    if (savedPrescriptionCount != prescriptionData.Count)
                    {
                        throw new InvalidOperationException(
                            $"Prescription save verification failed for medical record {medicalRecordId}. Expected {prescriptionData.Count}, found {savedPrescriptionCount} active prescription(s).");
                    }

                    // **Step 4: Update total harga prescription**
                    var latestPayment = paidPayments.OrderByDescending(x => x.Date).ThenByDescending(x => x.Id).FirstOrDefault();
                    await UpdateMedicalRecordPaymentStateAsync(
                        dbName,
                        medicalRecords,
                        totalNow,
                        netTotal,
                        totalPaid,
                        latestPayment?.PaymentMethodId,
                        canCreateJournal: true);
                    _logger.LogInformation("[PHARMACY_UPDATE] Stage=after_primary_save Tenant={Tenant} MedicalRecordId={MedicalRecordId}", dbName, medicalRecordId);

                    // **Step 5: Simpan event log**
                    stage = "before_event_log";
                    _logger.LogInformation("[PHARMACY_UPDATE] Stage={Stage} Tenant={Tenant} MedicalRecordId={MedicalRecordId} UserId={UserId}", stage, dbName, medicalRecordId, currentUserId);
                    await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, medicalRecords.Id, "EditMedicalRecordPrescription", MethodType.Update, nameof(MedicalRecords), JsonConvert.SerializeObject(request));
                    _logger.LogInformation("[PHARMACY_UPDATE] Stage=after_event_log Tenant={Tenant} MedicalRecordId={MedicalRecordId}", dbName, medicalRecordId);

                    _logger.LogInformation("[PHARMACY_UPDATE] Stage=success Tenant={Tenant} MedicalRecordId={MedicalRecordId}", dbName, medicalRecordId);
                    return prescriptionData;
                }
                return default(List<MedicalRecordsPrescriptions>);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[PHARMACY_UPDATE] Stage={Stage} Tenant={Tenant} MedicalRecordId={MedicalRecordId} ExceptionType={ExceptionType} InnerExceptionMessage={InnerExceptionMessage}",
                    stage, dbName, medicalRecordId, ex.GetType().FullName, ex.InnerException?.Message);
                ex.Source = $"MedicalRecordService.EditMedicalRecordPrescription:{console}";
                throw;
            }
        }

        public async Task<MedicalRecordsDetailResponse> UpdateDiscountAsync(int medicalRecordId, MedicalRecordDiscountRequest request, string dbName)
        {
            try
            {
                var currentUserId = await _currentUser.UserId;
                var billing = await GetBillingSnapshotAsync(dbName, medicalRecordId);
                var totalPaid = billing.PaidPayments.Sum(x => x.Total);
                var currentNetTotal = billing.NetTotal;

                if (totalPaid >= currentNetTotal && totalPaid > 0)
                {
                    throw new Exception("Discount cannot be changed after the medical record is fully paid.");
                }

                var normalizedMethod = NormalizeDiscountMethod(request?.DiscountMethod);
                double? discountValue = null;
                double? discountTotal = null;
                double? totalDiscounted = null;

                billing.MedicalRecord.Total = billing.GrossTotal;

                if (normalizedMethod == "none")
                {
                    billing.MedicalRecord.DiscountMethod = null;
                    billing.MedicalRecord.DiscountValue = null;
                    billing.MedicalRecord.DiscountTotal = null;
                    billing.MedicalRecord.TotalDiscounted = null;
                }
                else
                {
                    var rawValue = request?.DiscountValue ?? 0;
                    if (rawValue < 0)
                    {
                        throw new Exception("Discount value cannot be negative.");
                    }

                    if (normalizedMethod == "percentage")
                    {
                        if (rawValue > 100)
                        {
                            throw new Exception("Percentage discount cannot exceed 100.");
                        }

                        discountValue = rawValue;
                        discountTotal = billing.GrossTotal * rawValue / 100;
                    }
                    else if (normalizedMethod == "price")
                    {
                        if (rawValue > billing.GrossTotal)
                        {
                            throw new Exception("Discount amount cannot exceed total bill.");
                        }

                        discountValue = rawValue;
                        discountTotal = rawValue;
                    }
                    else
                    {
                        throw new Exception("Invalid discount method.");
                    }

                    totalDiscounted = billing.GrossTotal - discountTotal.Value;
                    if (totalDiscounted < 0)
                    {
                        throw new Exception("Discount cannot produce a negative payable amount.");
                    }

                    if (totalDiscounted < totalPaid)
                    {
                        throw new Exception("Discount cannot be greater than the remaining unpaid amount.");
                    }

                    billing.MedicalRecord.DiscountMethod = normalizedMethod;
                    billing.MedicalRecord.DiscountValue = discountValue;
                    billing.MedicalRecord.DiscountTotal = discountTotal;
                    billing.MedicalRecord.TotalDiscounted = totalDiscounted;
                }

                var finalNetTotal = billing.MedicalRecord.TotalDiscounted ?? billing.GrossTotal;
                if (finalNetTotal < totalPaid)
                {
                    throw new Exception("Discount cannot be greater than the remaining unpaid amount.");
                }

                var latestPayment = billing.PaidPayments.OrderByDescending(x => x.Date).ThenByDescending(x => x.Id).FirstOrDefault();
                await UpdateMedicalRecordPaymentStateAsync(
                    dbName,
                    billing.MedicalRecord,
                    billing.GrossTotal,
                    finalNetTotal,
                    totalPaid,
                    latestPayment?.PaymentMethodId,
                    canCreateJournal: true);
                await _unitOfWork.EventLogRepository.AddEventLogByParams(
                    dbName,
                    currentUserId,
                    billing.MedicalRecord.Id,
                    "UpdateMedicalRecordDiscount",
                    MethodType.Update,
                    nameof(MedicalRecords),
                    JsonConvert.SerializeObject(request));

                return await GetDetailMedicalRecords(billing.MedicalRecord.Id, dbName);
            }
            catch (Exception ex)
            {
                ex.Source = $"MedicalRecordService.UpdateDiscountAsync";
                throw;
            }
        }

        //public async Task<MedicalRecordsDetailResponse> PostAllMedicalRecords(MedicalRecordsDetailRequest request, string dbName)
        //{
        //    var currentUserId = await _currentUser.UserId;
        //    var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, request.MedicalRecordsId);
        //    var appointment = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecords.AppointmentId);
        //    var staff = await _unitOfWork.ProfileRepository.GetById(dbName, medicalRecords.StaffId);
        //    //update appointment status to pharmacy
        //    if (appointment.StatusId == 3)// check if the appointment is not edited
        //    {
        //        var currentStatus = 4; //update status to Pharmachy
        //        appointment.StatusId = currentStatus;
        //        FormatUtil.SetDateBaseEntity<MedicalRecords>(medicalRecords, true);
        //        await _unitOfWork.AppointmentRepository.Update(dbName, appointment);

        //        // add appointment activity
        //        var newAppointment = new AppointmentsActivity()
        //        {
        //            AppointmentId = appointment.Id,
        //            CurrentDate = DateTime.Now,
        //            CurrentStatusId = currentStatus,
        //            StaffId = medicalRecords.StaffId,
        //            Note = ""
        //        };
        //        FormatUtil.SetDateBaseEntity<AppointmentsActivity>(newAppointment);
        //        await _unitOfWork.AppointmentRepository.AddActivity(newAppointment, dbName);

        //        //add event log
        //        await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, appointment.Id, "PostAllMedicalRecords", MethodType.Update, nameof(Appointments), "Update status to : " + currentStatus);
        //    }

        //    var prescriptionData = new List<MedicalRecordsPrescriptions>();
        //    var diagnoseData = new List<MedicalRecordsDiagnoses>();

        //    // update data medical records
        //    medicalRecords.EndDate = DateTime.Now;
        //    if (request.Prescriptions.Count() > 0)
        //    {
        //        var currentTotal = medicalRecords.Total;
        //        if (appointment.StatusId != 3)// check if the appointment is edited
        //        {
        //            var currentPrescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
        //            var currentPresTotal = currentPrescriptions.Sum(x => x.Total);
        //            //kurangi nilai total medical records saat ini dengan total prescription
        //            currentTotal = medicalRecords.Total - currentPresTotal;

        //            //delete current presc
        //            await _unitOfWork.MedicalRecordsPrescriptionsRepository.RemoveRange(dbName, currentPrescriptions);
        //        }

        //        var totalPrescription = request.Prescriptions.Sum(x => x.Total);
        //        medicalRecords.Total = currentTotal + totalPrescription;

        //        // add data prescription
        //        foreach (var pItem in request.Prescriptions)
        //        {
        //            //trim all string
        //            FormatUtil.TrimObjectProperties(pItem);
        //            var entity = Mapping.Mapper.Map<MedicalRecordsPrescriptions>(pItem);
        //            FormatUtil.SetIsActive<MedicalRecordsPrescriptions>(entity, true);
        //            FormatUtil.SetDateBaseEntity<MedicalRecordsPrescriptions>(entity);
        //            entity.MedicalRecordsId = medicalRecords.Id;
        //            var newId = await _unitOfWork.MedicalRecordsPrescriptionsRepository.Add(dbName, entity);
        //            entity.Id = newId;
        //            prescriptionData.Add(entity);
        //        }
        //    }
        //    FormatUtil.SetDateBaseEntity<MedicalRecords>(medicalRecords);
        //    await _unitOfWork.MedicalRecordsRepository.Update(dbName, medicalRecords);

        //    // add data notes
        //    if (request.Notes != null)
        //    {
        //        if (appointment.StatusId != 3)// check if the appointment is edited
        //        {
        //            var currentNotes = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
        //            //delete current notes
        //            await _unitOfWork.MedicalRecordsNotesRepository.RemoveRange(dbName, currentNotes);
        //        }

        //        //trim all string
        //        FormatUtil.TrimObjectProperties(request.Notes);
        //        var entity = Mapping.Mapper.Map<MedicalRecordsNotes>(request.Notes);
        //        FormatUtil.SetIsActive<MedicalRecordsNotes>(entity, true);
        //        FormatUtil.SetDateBaseEntity<MedicalRecordsNotes>(entity);
        //        entity.MedicalRecordsId = medicalRecords.Id;
        //        entity.StaffId = medicalRecords.StaffId;
        //        var newId = await _unitOfWork.MedicalRecordsNotesRepository.Add(dbName, entity);
        //        entity.Id = newId;
        //    }

        //    var notes = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);

        //    if (appointment.StatusId != 3)// check if the appointment is edited
        //    {
        //        var currentDiagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
        //        //delete current diagnoses
        //        await _unitOfWork.MedicalRecordsDiagnosesRepository.RemoveRange(dbName, currentDiagnoses);
        //    }

        //    // add data diagnoses
        //    foreach (var dItem in request.Diagnoses)
        //    {
        //        //trim all string
        //        FormatUtil.TrimObjectProperties(dItem);
        //        var entity = Mapping.Mapper.Map<MedicalRecordsDiagnoses>(dItem);
        //        FormatUtil.SetIsActive<MedicalRecordsDiagnoses>(entity, true);
        //        FormatUtil.SetDateBaseEntity<MedicalRecordsDiagnoses>(entity);
        //        entity.MedicalRecordsId = medicalRecords.Id;
        //        var newId = await _unitOfWork.MedicalRecordsDiagnosesRepository.Add(dbName, entity);
        //        entity.Id = newId;
        //        diagnoseData.Add(entity);

        //        //check new diagnose
        //        var existDiagnose = await _unitOfWork.DiagnoseRepository.GetByFilter(dbName, new NameBaseEntityFilter() { Name = dItem.Diagnose });
        //        if (existDiagnose.TotalData < 1)
        //        {
        //            var newDiagnose = new Diagnoses()
        //            {
        //                Name = dItem.Diagnose,
        //            };
        //            _logger.LogInformation("Try add new diagnose : " + JsonConvert.SerializeObject(newDiagnose));
        //            FormatUtil.SetIsActive<Diagnoses>(newDiagnose, true);
        //            FormatUtil.SetDateBaseEntity<Diagnoses>(newDiagnose);

        //            var newDiagnoseId = await _unitOfWork.DiagnoseRepository.Add(dbName, newDiagnose);
        //            newDiagnose.Id = newDiagnoseId;
        //        }
        //    }

        //    var response = new MedicalRecordsDetailResponse
        //    {
        //        Id = medicalRecords.Id,
        //        Code = medicalRecords.Code,
        //        Staff = staff,
        //        Notes = notes,
        //        StartDate = medicalRecords.StartDate,
        //        EndDate = medicalRecords.EndDate.Value,
        //        TotalPrice = medicalRecords.Total,
        //        Prescriptions = prescriptionData,
        //        Diagnoses = diagnoseData
        //    };

        //    //add event log
        //    await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, response.Id, "PostAllMedicalRecords", MethodType.Update, nameof(MedicalRecordsDetailResponse), JsonConvert.SerializeObject(response));
        //    return response;
        //}
        public async Task<MedicalRecordsDetailResponse> PostAllMedicalRecords(MedicalRecordsDetailRequest request, string dbName)
        {
            try
            {

                if (request == null)
                {
                    throw new ArgumentNullException(nameof(request));
                }

                request.Prescriptions = RequirePrescriptionData(request.Prescriptions);

                var currentUserId = await _currentUser.UserId;
                var medicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, request.MedicalRecordsId);
                if (medicalRecords == null)
                {
                    throw new Exception("MedicalRecord not found");
                }
                var appointment = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecords.AppointmentId);
                var services = await _unitOfWork.ServicesRepository.GetById(dbName, appointment.ServiceId);
                var staff = await _unitOfWork.ProfileRepository.GetById(dbName, medicalRecords.StaffId);

                bool isOpname = request.IsOpname;
                bool isEdit = request.IsEdit;

                var prescriptionData = new List<MedicalRecordsPrescriptions>();
                var diagnoseData = new List<MedicalRecordsDiagnoses>();
                var stockChanges = new List<MedicalRecordStockChangeRequest>();
                var totalPaid = 0d;
                var projectedNetTotal = 0d;

                medicalRecords.EndDate = DateTime.Now;

                if (request.Prescriptions.Any())
                {
                    var servicePrice = services?.Price ?? 0;
                    var currentPrescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
                    var totalPrescription = request.Prescriptions.Sum(x => x.Total);
                    var projectedGrossTotal = servicePrice + totalPrescription;
                    var paidPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecords.Id, "MedicalRecord");
                    totalPaid = paidPayments.Sum(x => x.Total);
                    if (isOpname || isEdit)
                    {
                        var currentGrossTotal = servicePrice + currentPrescriptions.Sum(x => x.Total);
                        var currentNetTotal = ApplyMedicalRecordBillingTotals(medicalRecords, currentGrossTotal);
                        if (totalPaid > 0 && totalPaid + 0.01 >= currentNetTotal)
                        {
                            throw new InvalidOperationException("Prescriptions cannot be changed after the medical record is fully paid.");
                        }
                    }

                    projectedNetTotal = ApplyMedicalRecordBillingTotals(medicalRecords, projectedGrossTotal);
                    if (projectedNetTotal + 0.01 < totalPaid)
                    {
                        throw new InvalidOperationException("Updated medical record total cannot be less than payments already received.");
                    }

                    if (isOpname || isEdit)
                    {
                        foreach (var pItem in currentPrescriptions)
                        {
                            // **Step 1: Kembalikan stok untuk prescription yang akan dihapus**
                            if (pItem.Type == "Product")
                            {
                                stockChanges.Add(new MedicalRecordStockChangeRequest
                                {
                                    ProductId = pItem.ProductId,
                                    Quantity = pItem.Quantity,
                                    RestoreStock = true,
                                    ProfileId = medicalRecords.StaffId,
                                    Type = "Reserve Stock"
                                });
                            }
                        }

                        await _unitOfWork.ProductStockRepository.ApplyMedicalRecordStockChanges(dbName, stockChanges);
                        stockChanges.Clear();

                        await _unitOfWork.MedicalRecordsPrescriptionsRepository.DeactivateByMedicalRecordId(dbName, request.MedicalRecordsId);
                    }

                    medicalRecords.Total = projectedGrossTotal;

                    foreach (var pItem in request.Prescriptions)
                    {
                        FormatUtil.TrimObjectProperties(pItem);
                        var entity = Mapping.Mapper.Map<MedicalRecordsPrescriptions>(pItem);
                        FormatUtil.SetIsActive(entity, true);
                        FormatUtil.SetDateBaseEntity(entity);
                        entity.MedicalRecordsId = medicalRecords.Id;
                        var newId = await _unitOfWork.MedicalRecordsPrescriptionsRepository.Add(dbName, entity);
                        if (newId <= 0)
                        {
                            throw new InvalidOperationException($"Prescription insert returned an invalid id for medical record {medicalRecords.Id}.");
                        }
                        entity.Id = newId;
                        entity.Total = StockUtil.SafeParseDouble(entity.Total);
                        entity.Quantity = StockUtil.SafeParseDouble(entity.Quantity);
                        entity.Price = StockUtil.SafeParseDouble(entity.Price);
                        prescriptionData.Add(entity);

                        //update stock
                        if (pItem.Type == "Product")
                        {
                            stockChanges.Add(new MedicalRecordStockChangeRequest
                            {
                                ProductId = pItem.ProductId,
                                Quantity = pItem.Quantity,
                                RestoreStock = false,
                                ProfileId = medicalRecords.StaffId,
                                Type = "Add MedicalService"
                            });
                        }
                    }

                    await _unitOfWork.ProductStockRepository.ApplyMedicalRecordStockChanges(dbName, stockChanges);

                    var savedPrescriptionCount = (await _unitOfWork.MedicalRecordsPrescriptionsRepository
                        .GetByMedicalRecordId(dbName, medicalRecords.Id)).Count();
                    if (savedPrescriptionCount != prescriptionData.Count)
                    {
                        throw new InvalidOperationException(
                            $"Prescription save verification failed for medical record {medicalRecords.Id}. Expected {prescriptionData.Count}, found {savedPrescriptionCount} active prescription(s).");
                    }
                }

                if (!isOpname || isEdit)
                {
                    appointment.StatusId = 4; // Update status to Pharmacy
                    FormatUtil.SetDateBaseEntity(appointment, true);
                    await _unitOfWork.AppointmentRepository.Update(dbName, appointment);

                    var newAppointmentActivity = new AppointmentsActivity
                    {
                        AppointmentId = appointment.Id,
                        CurrentDate = DateTime.Now,
                        CurrentStatusId = appointment.StatusId,
                        StaffId = medicalRecords.StaffId,
                        Note = string.Empty
                    };
                    FormatUtil.SetIsActive<AppointmentsActivity>(newAppointmentActivity, true);
                    FormatUtil.SetDateBaseEntity(newAppointmentActivity);
                    await _unitOfWork.AppointmentRepository.AddActivity(newAppointmentActivity, dbName);

                    await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, appointment.Id, "PostAllMedicalRecords", MethodType.Update, nameof(Appointments), $"Update status to : {appointment.StatusId}");
                }

                var latestPrescriptionPayment = totalPaid > 0
                    ? (await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecords.Id, "MedicalRecord"))
                        .OrderByDescending(x => x.Date).ThenByDescending(x => x.Id).FirstOrDefault()
                    : null;
                await UpdateMedicalRecordPaymentStateAsync(
                    dbName,
                    medicalRecords,
                    medicalRecords.Total,
                    projectedNetTotal,
                    totalPaid,
                    latestPrescriptionPayment?.PaymentMethodId,
                    canCreateJournal: true);

                if (request.Notes != null)
                {
                    if (isOpname || isEdit)
                    {
                        var currentNotes = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
                        await _unitOfWork.MedicalRecordsNotesRepository.RemoveRange(dbName, currentNotes);
                    }

                    FormatUtil.TrimObjectProperties(request.Notes);
                    var notesEntity = Mapping.Mapper.Map<MedicalRecordsNotes>(request.Notes);
                    FormatUtil.SetIsActive(notesEntity, true);
                    FormatUtil.SetDateBaseEntity(notesEntity);
                    notesEntity.MedicalRecordsId = medicalRecords.Id;
                    notesEntity.StaffId = medicalRecords.StaffId;
                    var newId = await _unitOfWork.MedicalRecordsNotesRepository.Add(dbName, notesEntity);
                    notesEntity.Id = newId;
                }

                var notes = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, medicalRecords.Id);

                if (isOpname || isEdit)
                {
                    var currentDiagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, request.MedicalRecordsId);
                    await _unitOfWork.MedicalRecordsDiagnosesRepository.RemoveRange(dbName, currentDiagnoses);
                }

                foreach (var dItem in request.Diagnoses)
                {
                    FormatUtil.TrimObjectProperties(dItem);
                    var entity = Mapping.Mapper.Map<MedicalRecordsDiagnoses>(dItem);
                    FormatUtil.SetIsActive(entity, true);
                    FormatUtil.SetDateBaseEntity(entity);
                    entity.MedicalRecordsId = medicalRecords.Id;
                    var newId = await _unitOfWork.MedicalRecordsDiagnosesRepository.Add(dbName, entity);
                    entity.Id = newId;
                    diagnoseData.Add(entity);

                    var existDiagnose = await _unitOfWork.DiagnoseRepository.GetByFilter(dbName, new NameBaseEntityFilter { Name = dItem.Diagnose });
                    if (existDiagnose.TotalData < 1)
                    {
                        var newDiagnose = new Diagnoses { Name = dItem.Diagnose };
                        _logger.LogInformation($"Try add new diagnose: {JsonConvert.SerializeObject(newDiagnose)}");
                        FormatUtil.SetIsActive(newDiagnose, true);
                        FormatUtil.SetDateBaseEntity(newDiagnose);
                        var newDiagnoseId = await _unitOfWork.DiagnoseRepository.Add(dbName, newDiagnose);
                        newDiagnose.Id = newDiagnoseId;
                    }
                }

                var response = new MedicalRecordsDetailResponse
                {
                    Id = medicalRecords.Id,
                    Code = medicalRecords.Code,
                    Staff = staff,
                    Notes = notes,
                    DiscountMethod = medicalRecords.DiscountMethod,
                    DiscountValue = medicalRecords.DiscountValue,
                    DiscountTotal = medicalRecords.DiscountTotal,
                    TotalDiscounted = medicalRecords.TotalDiscounted,
                    StartDate = medicalRecords.StartDate,
                    EndDate = medicalRecords.EndDate ?? DateTime.MinValue,
                    TotalPrice = medicalRecords.Total,
                    Prescriptions = prescriptionData,
                    Diagnoses = diagnoseData
                };

                await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, response.Id, "PostAllMedicalRecords", MethodType.Update, nameof(MedicalRecordsDetailResponse), JsonConvert.SerializeObject(response));
                return response;
            }
            catch (Exception e)
            {
                e.Source = $"MedicalRecordService.PostAllMedicalRecords";
                await _unitOfWork.EventLogRepository.AddErrorEventLogByParams(dbName, nameof(MedicalRecordsDetailResponse), e);
                throw;
            }
        }

        public async Task<MedicalRecordsNotesResponse> PostMedicalRecordsNotes(MedicalRecordsNotesRequest request, string email, string dbName)
        {
            try
            {
                var currentUserId = await _currentUser.UserId;
                //trim all string
                FormatUtil.TrimObjectProperties(request);
                var entity = Mapping.Mapper.Map<MedicalRecordsNotes>(request);
                FormatUtil.SetIsActive<MedicalRecordsNotes>(entity, true);
                var staff = await _unitOfWork.ProfileRepository.GetByEmail(dbName, email);
                entity.StaffId = staff.Id;

                var checkType = await _unitOfWork.MedicalRecordsNotesRepository.CheckRecordType(dbName, request.MedicalRecordsId, request.Type);
                var noteId = 0;
                if (checkType == null)
                {
                    FormatUtil.SetDateBaseEntity<MedicalRecordsNotes>(entity);
                    noteId = await _unitOfWork.MedicalRecordsNotesRepository.Add(dbName, entity);

                    //add event log
                    await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, noteId, "PostMedicalRecordsNotes", MethodType.Create, nameof(MedicalRecordsNotes));
                }
                else
                {
                    noteId = checkType.Id;
                    entity.Id = checkType.Id;
                    FormatUtil.SetDateBaseEntity<MedicalRecordsNotes>(entity, true);
                    await _unitOfWork.MedicalRecordsNotesRepository.Update(dbName, entity);

                    //add event log
                    await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, entity.Id, "PostMedicalRecordsNotes", MethodType.Update, nameof(MedicalRecordsNotes));
                }

                var response = new MedicalRecordsNotesResponse
                {
                    Id = noteId,
                    MedicalRecordsId = request.MedicalRecordsId,
                    StaffId = entity.StaffId,
                    Title = entity.Title,
                    Type = entity.Type,
                    Value = entity.Value
                };
                return response;
            }
            catch (Exception ex)
            {
                ex.Source = $"AdditionalDataService.CreateAnimalAsync";
                throw;
            }
        }

        public async Task<MedicalRecordsNotesResponse> PutMedicalRecordsNotes(int id, MedicalRecordsNotesRequest request, string email, string dbName)
        {
            try
            {
                var currentUserId = await _currentUser.UserId;
                var staff = await _unitOfWork.ProfileRepository.GetByEmail(dbName, email);
                if (staff == null) _logger.LogInformation("Staff not found for this medical record.");

                var checkType = await _unitOfWork.MedicalRecordsNotesRepository.CheckRecordType(dbName, request.MedicalRecordsId, request.Type);
                if (checkType == null) _logger.LogInformation("Note type not found for this medical record.");
                _logger.LogInformation($"{checkType.Id}");

                var noteId = checkType.Id;


                //trim all string
                FormatUtil.TrimObjectProperties(request);
                var entity = Mapping.Mapper.Map<MedicalRecordsNotes>(request); // cek dulu
                FormatUtil.SetDateBaseEntity<MedicalRecordsNotes>(entity, true);

                MedicalRecordsNotes checkedEntity = await _unitOfWork.MedicalRecordsNotesRepository.GetById(dbName, noteId);
                if (checkedEntity == null) _logger.LogInformation("checkedEntity not found for this medical record.");

                if (checkedEntity.MedicalRecordsId != request.MedicalRecordsId) throw new Exception("Invalid medical records note");
                FormatUtil.ConvertUpdateObject<MedicalRecordsNotes, MedicalRecordsNotes>(entity, checkedEntity);
                FormatUtil.SetIsActive<MedicalRecordsNotes>(checkedEntity, true);
                await _unitOfWork.MedicalRecordsNotesRepository.Update(dbName, checkedEntity);

                //add event log
                await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, checkedEntity.Id, "PutMedicalRecordsNotes", MethodType.Update, nameof(MedicalRecordsNotes));

                var response = new MedicalRecordsNotesResponse
                {
                    Id = noteId,
                    MedicalRecordsId = request.MedicalRecordsId,
                    StaffId = staff.Id,
                    Title = request.Title,
                    Type = request.Type,
                    Value = request.Value
                };
                return response;
            }
            catch (Exception ex)
            {
                ex.Source = $"AdditionalDataService.PutMedicalRecordsNotes";
                throw;
            }
        }
        public async Task<IEnumerable<MedicalRecordsNotes>> GetMedicalRecordsNotes(int id, string dbName)
        {
            try
            {
                //get entity
                var entity = await _unitOfWork.MedicalRecordsNotesRepository.GetByMedicalRecordId(dbName, id);
                if (entity == null) throw new Exception("Entity not found");
                return entity;
            }
            catch (Exception ex)
            {
                ex.Source = $"MedicalRecordService.GetMedicalRecordsNotes";
                throw;
            }
        }

        public async Task DeleteMedicalRecordsNotes(int id, string dbName)
        {
            try
            {
                //get entity
                var entity = await _unitOfWork.MedicalRecordsNotesRepository.GetById(dbName, id);
                if (entity == null) throw new Exception("Entity not found");

                await _unitOfWork.MedicalRecordsNotesRepository.Remove(dbName, id);

                //add event log
                var currentUserId = await _currentUser.UserId;
                await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, id, "DeleteMedicalRecordsNotes", MethodType.Delete, nameof(MedicalRecordsNotes));
            }
            catch (Exception ex)
            {
                ex.Source = $"MedicalRecordService.DeleteMedicalRecordsNotes";
                throw;
            }
        }

        public async Task<MedicalDocsRequirementResponse> GetMedicalRecordRequirement(int medicalRecordId, string dbName)
        {
            try
            {
                var responseClinic = await _unitOfWork.ClinicsRepository.GetAll(dbName);
                var responseMedicalRecords = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, medicalRecordId);
                var responseVet = await _unitOfWork.ProfileRepository.GetById(dbName, responseMedicalRecords.StaffId);
                var responseAppointment = await _unitOfWork.AppointmentRepository.GetById(dbName, responseMedicalRecords.AppointmentId);
                var responsePatient = await _unitOfWork.PatientsRepository.GetById(dbName, responseAppointment.PatientsId);
                var responsePatientStatistic = await _unitOfWork.PatientsStatisticRepository.ReadPatientsStatisticAsync(responseAppointment.PatientsId, dbName);
                var patientStatistic = await GetPatientStatisticLatest(responsePatientStatistic, dbName);
                var responseOwner = await _unitOfWork.OwnersRepository.GetById(dbName, responseAppointment.OwnersId);
                var responseDiagnose = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, responseMedicalRecords.Id);
                var response = new MedicalDocsRequirementResponse
                {
                    ClinicData = responseClinic.First(),
                    MedicalData = responseMedicalRecords,
                    OwnerData = responseOwner,
                    PatientData = responsePatient,
                    PatientLatestStatistic = patientStatistic,
                    MedicalDiagnoses = responseDiagnose,
                    VetName = responseVet.Name
                };
                return response;
            }
            catch (Exception ex)
            {
                ex.Source = $"MedicalRecordService.GetMedicalRecordRequirement";
                throw;
            }
        }

        private async Task<IEnumerable<PatientsStatisticResponse>> GetPatientStatisticLatest(IEnumerable<PatientsStatisticDto> dtoData, string dbName)
        {
            var result = new List<PatientsStatisticResponse>();
            foreach (var item in dtoData)
            {
                string change;
                string beforeValueText = item.Before != null ? $"{item.Before} {item.Unit}" : "null";
                if (item.Type == "Blood Pressure")
                {
                    change = "";
                }
                else if (item.Before == null)
                {
                    change = null;
                }
                else
                {
                    double latestValue = double.Parse(item.Latest);
                    double beforeValue = double.Parse(item.Before);
                    double changeValue = latestValue - beforeValue;
                    double changePercentage = (latestValue / beforeValue) * 100;
                    change = $"{changeValue} ({changePercentage.ToString("0.00")}%)";
                }
                var checkedAt = FormatUtil.GetTimeAgo(item.CreatedAt);
                var staff = await _unitOfWork.ProfileRepository.GetById(dbName, item.StaffId);
                var newResponse = new PatientsStatisticResponse()
                {
                    Latest = $"{item.Latest} {item.Unit}",
                    Before = beforeValueText,
                    Change = change,
                    PatientId = item.PatientId,
                    Type = item.Type,
                    CheckedAt = checkedAt,
                    CheckedBy = staff.Name
                };
                result.Add(newResponse);
            }
            return result;
        }
        public async Task<OrdersPaymentResponse> AddOrdersPaymentAsync(OrdersPaymentRequest request, string dbName)
        {
            var stage = "initialize";
            var paymentId = 0;
            try
            {
                var currentUserId = await _currentUser.UserId;
                //trim all string
                FormatUtil.TrimObjectProperties(request);
                var entity = Mapping.Mapper.Map<OrdersPayment>(request);
                FormatUtil.SetIsActive<OrdersPayment>(entity, true);
                FormatUtil.SetDateBaseEntity<OrdersPayment>(entity);
                entity.Type = "MedicalRecord";
                if (request.Total <= 0)
                {
                    throw new Exception("Payment amount must be greater than zero.");
                }

                var lastPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, request.OrderId, entity.Type);
                var getTotalLastPayment = lastPayments.Sum(x => x.Total);

                var medicalRecord = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, request.OrderId);
                if (medicalRecord == null) throw new Exception("MedicalRecord not found");
                var appointment = await _unitOfWork.AppointmentRepository.GetById(dbName, medicalRecord.AppointmentId);
                var services = appointment != null
                    ? await _unitOfWork.ServicesRepository.GetById(dbName, appointment.ServiceId)
                    : null;
                var prescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, medicalRecord.Id);
                var recalculatedTotal = (services?.Price ?? 0) + (prescriptions?.Sum(x => x.Total) ?? 0);
                var totalPrice = ApplyMedicalRecordBillingTotals(medicalRecord, recalculatedTotal);

                var totalPayments = getTotalLastPayment + request.Total;
                var isDownPayment = request.Note?.Contains("down payment", StringComparison.OrdinalIgnoreCase) == true;
                if (totalPayments > totalPrice && !isDownPayment)
                {
                    throw new Exception("Total payment cannot be greater than the remaining medical record bill.");
                }

                //update status
                var paymentStatus = "Paid";
                entity.Status = paymentStatus;
                stage = "before_primary_save";
                _logger.LogInformation("[PAYMENT_CREATE] Stage={Stage} Tenant={Tenant} OrderId={OrderId}", stage, dbName, request.OrderId);
                var newId = await _unitOfWork.OrdersPaymentRepository.Add(dbName, entity);
                entity.Id = newId;
                paymentId = newId;
                _logger.LogInformation("[PAYMENT_CREATE] Stage=after_primary_save Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId}", dbName, request.OrderId, paymentId);

                stage = "before_payment_event_log";
                _logger.LogInformation("[PAYMENT_CREATE] Stage={Stage} Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId} UserId={UserId}", stage, dbName, request.OrderId, paymentId, currentUserId);
                await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, newId, "AddOrdersPaymentAsync", MethodType.Create, nameof(OrdersPayment));
                _logger.LogInformation("[PAYMENT_CREATE] Stage=after_payment_event_log Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId}", dbName, request.OrderId, paymentId);

                paymentStatus = ResolvePaymentStatus(totalPayments, totalPrice);
                await UpdateMedicalRecordPaymentStateAsync(
                    dbName,
                    medicalRecord,
                    recalculatedTotal,
                    totalPrice,
                    totalPayments,
                    request.PaymentMethodId,
                    canCreateJournal: true);

                if ((totalPayments) >= totalPrice)
                {
                    //TODO:dipindah saat update presc
                    //foreach (var item in prescriptions)
                    //{
                    //    if (item.Type == "Product")
                    //    {
                    //        var productStock = await _unitOfWork.ProductStockRepository.WhereFirstQuery(dbName, $"ProductId = {item.ProductId}");
                    //        var tuple = StockUtil.CalculateProductStockMinVolume(productStock, item.Quantity);
                    //        tuple.Item2.Type = "MedicalRecord";
                    //        tuple.Item2.ProfileId = medicalRecord.StaffId;

                    //        FormatUtil.SetIsActive<ProductStockHistorical>(tuple.Item2, true);
                    //        FormatUtil.SetDateBaseEntity<ProductStockHistorical>(tuple.Item2);

                    //        await _unitOfWork.ProductStockRepository.Update(dbName, tuple.Item1);
                    //        await _unitOfWork.ProductStockHistoricalRepository.Add(dbName, tuple.Item2);
                    //    }
                    //}
                }
                else
                {
                    paymentStatus = "Paid Less";
                }

                //add event log
                stage = "before_request_event_log";
                _logger.LogInformation("[PAYMENT_CREATE] Stage={Stage} Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId}", stage, dbName, request.OrderId, paymentId);
                await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, request.OrderId, "AddOrdersPaymentAsync", MethodType.Create, nameof(OrdersPaymentRequest), JsonConvert.SerializeObject(request));
                _logger.LogInformation("[PAYMENT_CREATE] Stage=after_request_event_log Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId}", dbName, request.OrderId, paymentId);

                ////send email to owner pet
                //var owner = await _unitOfWork.OwnersRepository.ReadByPatientIdAsync(medicalRecord.PatientId, dbName);
                //if (owner != null)
                //{
                //    if (!string.IsNullOrEmpty(owner.Email))
                //    {
                //        var clinics = await _unitOfWork.ClinicsRepository.GetAll(dbName);
                //        var clinic = clinics.FirstOrDefault();


                //        var code = EncryptionHelper.EncryptString(dbName);
                //        var urlId = EncryptionHelper.EncryptString(medicalRecord.Id.ToString());
                //        var queryUrl = $"?e={code}&d={urlId}";
                //        var data = new EmailSenderData
                //        {
                //            Subject = "Appointment Invoice",
                //            To = owner.Email,
                //            CC = new List<Address>()
                //            {
                //            },
                //            EmailData = new InvoiceEmailData()
                //            {
                //                ClinicName = clinic.Name,
                //                OwnerName = owner.Name,
                //                Url = baseurl + queryUrl,
                //                Date = DateTime.Now
                //            }
                //        };

                //        await _emailsender.Send(data);
                //    }
                //}
                //else
                //{
                //    _logger.LogInformation("Owner null");
                //}

                var result = new OrdersPaymentResponse
                {
                    Date = request.Date,
                    OrderId = request.OrderId,
                    PaymentMethodId = request.PaymentMethodId,
                    Total = request.Total,
                    LessTotal = totalPrice - totalPayments,
                    Status = paymentStatus,
                    Type = entity.Type
                };
                _logger.LogInformation("[PAYMENT_CREATE] Stage=success Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId}", dbName, request.OrderId, paymentId);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[PAYMENT_CREATE] Stage={Stage} Tenant={Tenant} OrderId={OrderId} PaymentId={PaymentId} ExceptionType={ExceptionType} InnerExceptionMessage={InnerExceptionMessage}",
                    stage, dbName, request?.OrderId, paymentId, ex.GetType().FullName, ex.InnerException?.Message);
                ex.Source = $"MedicalRecordService.AddOrdersPaymentAsync";
                throw;
            }
        }

        public async Task<OrdersPaymentResponse> UpdateOrdersPaymentAsync(int paymentId, OrdersPaymentRequest request, string dbName)
        {
            try
            {
                var currentUserId = await _currentUser.UserId;
                FormatUtil.TrimObjectProperties(request);

                if (request.Total <= 0)
                {
                    throw new Exception("Payment amount must be greater than zero.");
                }

                var payment = await _unitOfWork.OrdersPaymentRepository.GetById(dbName, paymentId);
                if (payment == null || payment.IsActive != true)
                {
                    throw new Exception("Medical payment not found.");
                }

                if (!string.Equals(payment.Type, "MedicalRecord", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("Payment type is invalid.");
                }

                if (payment.OrderId != request.OrderId)
                {
                    throw new Exception("Payment does not belong to this medical record.");
                }

                var billing = await GetBillingSnapshotAsync(dbName, payment.OrderId);
                var totalPaidBefore = billing.PaidPayments.Sum(x => x.Total);
                var otherPaidTotal = billing.PaidPayments.Where(x => x.Id != paymentId).Sum(x => x.Total);
                var netTotal = billing.NetTotal;

                if (totalPaidBefore >= netTotal && !string.Equals(billing.MedicalRecord.PaymentStatus, "Paid Less", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("Paid medical record payments cannot be edited after the bill is fully settled.");
                }

                var newTotalPaid = otherPaidTotal + request.Total;
                if (newTotalPaid > netTotal)
                {
                    throw new Exception("Total payment cannot be greater than the remaining medical record bill.");
                }

                payment.PaymentMethodId = request.PaymentMethodId;
                payment.Date = request.Date;
                payment.Total = request.Total;
                payment.Status = "Paid";
                payment.Note = string.IsNullOrWhiteSpace(payment.Note) && string.IsNullOrWhiteSpace(request.Note)
                    ? "Payment"
                    : request.Note ?? payment.Note;

                FormatUtil.SetDateBaseEntity<OrdersPayment>(payment, true);
                await _unitOfWork.OrdersPaymentRepository.Update(dbName, payment);

                await UpdateMedicalRecordPaymentStateAsync(
                    dbName,
                    billing.MedicalRecord,
                    billing.GrossTotal,
                    netTotal,
                    newTotalPaid,
                    request.PaymentMethodId,
                    canCreateJournal: totalPaidBefore < netTotal);

                await _unitOfWork.EventLogRepository.AddEventLogByParams(
                    dbName,
                    currentUserId,
                    payment.Id,
                    "UpdateOrdersPaymentAsync",
                    MethodType.Update,
                    nameof(OrdersPayment),
                    JsonConvert.SerializeObject(request));

                return new OrdersPaymentResponse
                {
                    Date = payment.Date,
                    OrderId = payment.OrderId,
                    PaymentMethodId = payment.PaymentMethodId,
                    Total = payment.Total,
                    LessTotal = netTotal - newTotalPaid,
                    Status = ResolvePaymentStatus(newTotalPaid, netTotal),
                    Type = payment.Type,
                    Note = payment.Note
                };
            }
            catch (Exception ex)
            {
                ex.Source = $"MedicalRecordService.UpdateOrdersPaymentAsync";
                throw;
            }
        }

        public async Task<IEnumerable<OrdersPayment>> GetOrdersPaymentAsync(int medicalRecordId, string dbName)
        {
            try
            {
                var type = "MedicalRecord";
                var lastPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, medicalRecordId, type);
                var getTotalLastPayment = lastPayments.Sum(x => x.Total);

                return lastPayments;
            }
            catch (Exception ex)
            {
                ex.Source = $"OrderService.GetOrdersPaymentAsync";
                throw;
            }
        }

        public async Task<IEnumerable<PatientDiagnosesResponse>> GetPatientDiagnose(int patientId, string dbName)
        {
            var result = new List<PatientDiagnosesResponse>();
            var mapData = new List<string>();
            var data = await _unitOfWork.AppointmentRepository.GetBookingHistoryPatient(dbName, patientId);
            if (data.Count() > 0)
            {
                foreach (var item in data.Select(x => x.MedicalRecordsId))
                {
                    var diagnoses = await _unitOfWork.MedicalRecordsDiagnosesRepository.GetByMedicalRecordId(dbName, item);
                    mapData.AddRange(diagnoses.Select(x => x.Diagnose));
                }

                if (mapData.Count() > 0)
                {
                    result = mapData.GroupBy(x => x).Select(g => new PatientDiagnosesResponse
                    {
                        Diagnose = g.Key,
                        Count = g.Count(),
                        Percentage = (g.Count() / (double)mapData.Count()) * 100
                    }).ToList();
                }
            }
            return result;
        }

        public async Task<OpnamePatients> PostCloseOpname(int medId, string dbName)
        {
            var currentUserId = await _currentUser.UserId;
            var getMedical = await _unitOfWork.MedicalRecordsRepository.GetById(dbName, medId);
            if (getMedical == null) throw new Exception("Medical record not found");
            var getPatientOpname = await _unitOfWork.OpnamePatientsRepository.GetByMedId(dbName, medId);
            var dataOpnamePatients = getPatientOpname.Data.FirstOrDefault();
            if (dataOpnamePatients == null) throw new Exception("Opname not found");
            if (dataOpnamePatients.Status == "Done") throw new Exception("Opname invalid");
            var getAppointment = await _unitOfWork.AppointmentRepository.GetById(dbName, getMedical.AppointmentId);
            if (getAppointment == null) throw new Exception("Appointment not found");
            if (getAppointment.StatusId != 3) throw new Exception("Appointment invalid");

            var getOpname = await _unitOfWork.OpnamesRepository.GetById(dbName, dataOpnamePatients.OpnameId);
            var duration = FormatUtil.CalculateDaysBetween(dataOpnamePatients.StartTime, DateTime.Now);
            var totalOpnamePrice = dataOpnamePatients.Price * duration;

            var prescriptions = await _unitOfWork.MedicalRecordsPrescriptionsRepository.GetByMedicalRecordId(dbName, getMedical.Id);
            var checkOpnameService = prescriptions.Where(x => x.ProductId == 0 && x.ProductName == getOpname.Name).FirstOrDefault();
            var appointmentService = await _unitOfWork.ServicesRepository.GetById(dbName, getAppointment.ServiceId);
            var currentGrossTotal = (appointmentService?.Price ?? 0) + prescriptions.Sum(x => x.Total);
            var paidPayments = await _unitOfWork.OrdersPaymentRepository.GetPaidByOrderId(dbName, getMedical.Id, "MedicalRecord");
            var totalPaid = paidPayments.Sum(x => x.Total);
            var currentNetTotal = ApplyMedicalRecordBillingTotals(getMedical, currentGrossTotal);
            if (totalPaid > 0 && totalPaid + 0.01 >= currentNetTotal)
            {
                throw new InvalidOperationException("Opname charges cannot be added after the medical record is fully paid.");
            }

            var projectedGrossTotal = currentGrossTotal
                + (checkOpnameService == null ? totalOpnamePrice : 0);
            var projectedNetTotal = ApplyMedicalRecordBillingTotals(getMedical, projectedGrossTotal);
            if (projectedNetTotal + 0.01 < totalPaid)
            {
                throw new InvalidOperationException("Updated medical record total cannot be less than payments already received.");
            }

            //update status patient opname to done
            dataOpnamePatients.Status = "Done";
            dataOpnamePatients.EndTime = DateTime.Now;
            dataOpnamePatients.TotalPrice = totalOpnamePrice;
            FormatUtil.SetDateBaseEntity(dataOpnamePatients, true);
            await _unitOfWork.OpnamePatientsRepository.Update(dbName, dataOpnamePatients);

            //check sudah ada opname yg sama atau belum
            if (checkOpnameService == null)
            {
                //add opname as prescription
                var newPrescription = new MedicalRecordsPrescriptions()
                {
                    MedicalRecordsId = getMedical.Id,
                    PrescriptionAmount = duration, //duration
                    PrescriptionFrequency = "",
                    ProductId = 0,
                    Type = "Service",
                    ProductName = getOpname.Name,
                    Price = dataOpnamePatients.Price,
                    Total = dataOpnamePatients.TotalPrice,
                    Quantity = duration //duration
                };

                FormatUtil.TrimObjectProperties(newPrescription);
                var entity = Mapping.Mapper.Map<MedicalRecordsPrescriptions>(newPrescription);
                FormatUtil.SetIsActive<MedicalRecordsPrescriptions>(entity, true);
                FormatUtil.SetDateBaseEntity<MedicalRecordsPrescriptions>(entity);
                var newId = await _unitOfWork.MedicalRecordsPrescriptionsRepository.Add(dbName, entity);
                entity.Id = newId;

                //update medicalRecords total
            }

            var latestPayment = paidPayments.OrderByDescending(x => x.Date).ThenByDescending(x => x.Id).FirstOrDefault();
            await UpdateMedicalRecordPaymentStateAsync(
                dbName,
                getMedical,
                projectedGrossTotal,
                projectedNetTotal,
                totalPaid,
                latestPayment?.PaymentMethodId,
                canCreateJournal: true);

            //update appointment status to pharmacy (4)
            getAppointment.StatusId = 4; // Update status to Pharmacy
            FormatUtil.SetDateBaseEntity(getAppointment, true);
            await _unitOfWork.AppointmentRepository.Update(dbName, getAppointment);

            var newAppointmentActivity = new AppointmentsActivity
            {
                AppointmentId = getAppointment.Id,
                CurrentDate = DateTime.Now,
                CurrentStatusId = getAppointment.StatusId,
                StaffId = getMedical.StaffId,
                Note = string.Empty
            };
            FormatUtil.SetIsActive<AppointmentsActivity>(newAppointmentActivity, true);
            FormatUtil.SetDateBaseEntity(newAppointmentActivity);
            await _unitOfWork.AppointmentRepository.AddActivity(newAppointmentActivity, dbName);

            await _unitOfWork.EventLogRepository.AddEventLogByParams(dbName, currentUserId, dataOpnamePatients.Id, "PostCloseOpname", MethodType.Update, nameof(OpnamePatients), $"Update status to : Done");
            return dataOpnamePatients;
        }

        public async Task<List<MedicalRecordServicesReportDto>> GetMedicalRecordServicesReportRawSqlAsync(string dbName, string? startDate = null, string? endDate = null)
        {
            var data = await _unitOfWork.MedicalRecordsRepository.GetMedicalRecordServicesReportAsync(dbName, startDate, endDate);
            return data;
        }

        public async Task<DoctorPerformanceResponse> GetDoctorPerformance(string dbName, int year)
        {
            var rawData = await _unitOfWork.MedicalRecordsRepository.GetDoctorPerformanceRaw(dbName, year);

            var grouped = rawData
                .GroupBy(x => new { x.DoctorId, x.DoctorName })
                .Select(g => new DoctorPerformanceDto
                {
                    DoctorId = g.Key.DoctorId,
                    DoctorName = g.Key.DoctorName,
                    Monthly = Enumerable.Range(1, 12)
                        .ToDictionary(
                            m => m,
                            m => g.FirstOrDefault(x => x.Month == m)?.Total ?? 0
                        )
                })
                .ToList();

            return new DoctorPerformanceResponse
            {
                Year = year,
                Doctors = grouped
            };
        }

        public async Task<IEnumerable<MedicalRecordsNotes>> GetNotesForMigration(string dbName, int batchCount)
        {
            return await _unitOfWork.MedicalRecordsNotesRepository.GetNotesForMigration(dbName, batchCount);
        }

        public async Task UpdateNoteHtml(int id, string updatedHtml, string dbName)
        {
            var note = await _unitOfWork.MedicalRecordsNotesRepository.GetById(dbName, id);
            if (note == null) throw new Exception("Medical records note not found.");

            note.Value = updatedHtml;
            FormatUtil.SetDateBaseEntity<MedicalRecordsNotes>(note, true);
            await _unitOfWork.MedicalRecordsNotesRepository.Update(dbName, note);
        }
    }
}
