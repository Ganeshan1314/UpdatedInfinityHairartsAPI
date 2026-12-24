using Microsoft.Extensions.Caching.Memory;
using Dapper;
using InfinityHairartsAPI.Modals;
using Newtonsoft.Json;
using System.Configuration;
using System.Data;
using System.Globalization;
using System.Data.SqlClient;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Twilio;
using Twilio.Rest.Lookups.V2;
using static InfinityHairartsAPI.Modals.AppoinmentModal;
using static Org.BouncyCastle.Crypto.Engines.SM2Engine;

namespace InfinityHairartsAPI.Services
{
    public class AppoinmentService
    {
        private sealed class CheckoutSlotLock
        {
            public DateTime BookingDate { get; set; }
            public Guid TimeAllocationID { get; set; }
        }

        SqlConnection con;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IConfiguration _configuration;
        public string selectedCustomerHairCutItem()
        {
            try
            {

            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
            }
            return "";
        }
        public AppoinmentService(IHttpContextAccessor httpContextAccessor, IConfiguration configuration)
        {
            _httpContextAccessor = httpContextAccessor;
            _configuration = configuration;
        }
        private static readonly Microsoft.Extensions.Caching.Memory.MemoryCache SlotCache = new(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        private static readonly TimeSpan SlotCacheTtl = TimeSpan.FromSeconds(20);
        private sealed class DatedBookableTime { public DateTime BookingDate { get; set; } public Guid TimeAllocationID { get; set; } }
        // A salon's daily times plus any per-date overrides (a date with an override uses only its own times).
        private sealed class SalonBookableTimes(HashSet<Guid> daily, Dictionary<DateTime, HashSet<Guid>> byDate)
        {
            public bool HasAnyTimes => daily.Count > 0 || byDate.Values.Any(times => times.Count > 0);
            public bool IsAllowed(DateTime day, Guid timeId) =>
                byDate.TryGetValue(day.Date, out var own) ? own.Contains(timeId) : daily.Contains(timeId);
        }

        public SqlConnection DBConnection()
        {
            var con = new SqlConnection(_configuration.GetConnectionString("dbconnection"));
            con.Open();
            return con;
        }
        public Tuple<List<Dictionary<string, object>>, string> getTimeAllocation()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            Dictionary<string, object> dict = new Dictionary<string, object>();
            DataTable DT = new DataTable();
            string Message = string.Empty;
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    var Reader = con.ExecuteReader("getTimeAllocation", commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DT.Load(Reader);
                }
                list = returnList(DT);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(list, Message);
        }
        public Tuple<List<Dictionary<string, object>>, string> getHairCut_GroupMaster()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            Dictionary<string, object> dict = new Dictionary<string, object>();
            DataTable DT = new DataTable();
            string Message = string.Empty;
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    var Reader = con.ExecuteReader("getHairCut_GroupMaster", commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DT.Load(Reader);
                }
                list = returnList(DT);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(list, Message);
        }
        // Public catalog: served from memory and refreshed in the background so a slow
        // database does not stall every customer (see PublicCatalogCache).
        public Tuple<List<Dictionary<string, object>>, string> filterHariCutItemGroupMaster(Guid HairCutItemGroupMaster_ID)
            => PublicCatalogCache.GetOrLoad("services:group:" + HairCutItemGroupMaster_ID,
                () => LoadFilterHariCutItemGroupMaster(HairCutItemGroupMaster_ID), result => result.Item2 == "Success");
        private Tuple<List<Dictionary<string, object>>, string> LoadFilterHariCutItemGroupMaster(Guid HairCutItemGroupMaster_ID)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            Dictionary<string, object> dict = new Dictionary<string, object>();
            DataTable DT = new DataTable();
            string Message = string.Empty;
            DataTable DTfilterHariCutItemGroupMaster = new DataTable();
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("HairCutItemGroupMaster_ID", HairCutItemGroupMaster_ID);
                    var Reader = con.ExecuteReader("getHairCutItemGroupMaster", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 20);
                    DT = new DataTable();
                    DT.Load(Reader);
                }
                int OrderID = Convert.ToInt32(DT.Rows[0]["OrderID"]);
                if (HairCutItemGroupMaster_ID != Guid.Empty)
                {
                    if (OrderID == 1)
                    {
                        con = DBConnection();
                        SqlCommand cmd = new SqlCommand();
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.CommandTimeout = 20;
                        cmd.Connection = con;
                        cmd.CommandText = "getHairCut_Item_List";
                        SqlDataAdapter adp = new SqlDataAdapter(cmd);
                        DT = new DataTable();
                        DTfilterHariCutItemGroupMaster = new DataTable();
                        adp.Fill(DTfilterHariCutItemGroupMaster);
                        string AWSFolderPath = string.Empty;
                        //string ShowCustomerImage = ConfigurationManager.AppSettings["ShowCustomerImage"];
                        string ShowCustomerImage = _configuration.GetValue<string>("ShowCustomerImage") ?? string.Empty;
                        for (int i = 0; i < DT.Rows.Count; i++)
                        {
                            AWSFolderPath = ShowCustomerImage + Convert.ToString(DT.Rows[i]["HairCutItemImage"]);
                            DT.Rows[i]["HairCutItemImageS3Path"] = AWSFolderPath;
                        }
                    }
                    else
                    {
                        //for (int i = 0; i < HairCutItemGroupMaster_ID.Length; i++)
                        {
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("HairCutItemGroupMaster_ID", HairCutItemGroupMaster_ID);
                                var Reader = con.ExecuteReader("filterHariCutItemGroupMaster", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 20);
                                DT = new DataTable();
                                DT.Load(Reader);
                            }
                            DTfilterHariCutItemGroupMaster.Merge(DT, true);
                        }
                    }

                }
                else
                {
                    con = DBConnection();
                    SqlCommand cmd = new SqlCommand();
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.CommandTimeout = 20;
                    cmd.Connection = con;
                    cmd.CommandText = "getHairCut_Item_List";
                    SqlDataAdapter adp = new SqlDataAdapter(cmd);
                    DT = new DataTable();
                    DTfilterHariCutItemGroupMaster = new DataTable();
                    adp.Fill(DTfilterHariCutItemGroupMaster);
                    string AWSFolderPath = string.Empty;
                    //string ShowCustomerImage = ConfigurationManager.AppSettings["ShowCustomerImage"];
                    string ShowCustomerImage = _configuration.GetValue<string>("ShowCustomerImage") ?? string.Empty;
                    for (int i = 0; i < DT.Rows.Count; i++)
                    {
                        AWSFolderPath = ShowCustomerImage + Convert.ToString(DT.Rows[i]["HairCutItemImage"]);
                        DT.Rows[i]["HairCutItemImageS3Path"] = AWSFolderPath;
                    }
                }
                list = returnList(DTfilterHariCutItemGroupMaster);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(list, Message);
        }
        public List<Dictionary<string, object>> returnList(DataTable DT)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            Dictionary<string, object> dict = new Dictionary<string, object>();
            try
            {
                foreach (DataRow row in DT.Rows)
                {
                    dict = new Dictionary<string, object>();
                    foreach (DataColumn col in DT.Columns)
                    {

                        dict.Add(col.ColumnName, row[col]);
                    }
                    list.Add(dict);
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
            }
            return list;
        }
        public Tuple<string, List<Dictionary<string, object>>> bookHairCutItemSeat()
        {
            List<Dictionary<string, object>> listbookHairCutItemSeat = new List<Dictionary<string, object>>();
            string Message = string.Empty;
            try
            {

            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                listbookHairCutItemSeat = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(Message, listbookHairCutItemSeat);
        }
        // True when the booking being prepared has a salon that does not offer this service.
        // With no booking or salon known yet, confirmation makes the decision.
        private bool IsOutsideBookingSalon(Guid service, string? customerValue)
        {
            var bookingValue = _httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID");
            if (!Guid.TryParse(customerValue, out var customer) || !Guid.TryParse(bookingValue, out var booking))
            {
                return false;
            }
            using var db = DBConnection();
            if (!SalonServiceRules.IsInstalled(db))
            {
                return false;
            }
            var salon = db.QueryFirstOrDefault<Guid?>(
                "SELECT SalonMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@booking AND CustomerID=@customer",
                new { booking, customer });
            return salon.HasValue && !SalonServiceRules.IsBookable(db, salon.Value, service);
        }

        public Tuple<string, int, List<Dictionary<string, object>>> AddtoCartHairCutItem(AddtoCartModal modal)
        {
            string Message = string.Empty;
            int countUniqueBillID = 0;
            Guid HairCut_Item_ID = modal.HairCut_Item_ID;
            List<Dictionary<string, object>> listCartItems = new List<Dictionary<string, object>>();
            try
            {
                Guid UniqueBillID = Guid.NewGuid();
                Guid SeatBookingDetailsID = Guid.Empty;
                DataTable DTgetCountCustomerBill = new DataTable();
                DataTable DTCustomerRegistration = new DataTable();
                int CusotmerBillCount = 0;
                string BillIDFormat = string.Empty;
                string CustomerBillID = "";
                string[] CustomerBillIDArray;
                string UniqueCustomerUserBillID = string.Empty;
                Guid CustomerID = Guid.Empty;
                var varCustomerID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID"));

                // Checked before the cart is touched. Confirmation checks again (CustomerReservationStore).
                if (IsOutsideBookingSalon(HairCut_Item_ID, varCustomerID))
                {
                    return Tuple.Create(SalonServiceRules.ServiceUnavailable, countUniqueBillID, listCartItems);
                }

                removeClientSideCartItem(modal);

                if (!string.IsNullOrWhiteSpace(varCustomerID))
                {
                    CustomerID = new Guid(varCustomerID);
                    var varSeatBookingDetailsID = _httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID");
                    SeatBookingDetailsID = !string.IsNullOrWhiteSpace(varSeatBookingDetailsID) ? new Guid(varSeatBookingDetailsID) : Guid.Empty;
                }
                else
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message, countUniqueBillID, listCartItems);
                }
                DateTime CreateDate = DateTime.Now;
                double Item_Price;
                CustomerBillIDArray = CustomerID.ToString().Split('-');
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.QuerySingle("getCustomerCusotmerBillCount", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    CusotmerBillCount = Reader.UniqueBillID;
                    CusotmerBillCount = CusotmerBillCount + 1;
                }
                CustomerBillID = CustomerBillIDArray[CustomerBillIDArray.Length - 1].ToString() + CusotmerBillCount;
                BillIDFormat = CustomerBillIDArray[CustomerBillIDArray.Length - 1].ToString();
                DataTable DTHairCutItemBillMaster = new DataTable();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                    var Reader = con.ExecuteReader(
                        "getLatestActiveHairCutItemBillMasterPrimary",
                        Parameter,
                        commandType: CommandType.StoredProcedure,
                        commandTimeout: 0);
                    DTHairCutItemBillMaster = new DataTable();
                    DTHairCutItemBillMaster.Load(Reader);
                }
                if (DTHairCutItemBillMaster.Rows.Count == 0)
                {
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("UniqueBillID", UniqueBillID);
                        Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                        Parameter.Add("CustomerBillID", CustomerBillID);
                        Parameter.Add("BillIDFormat", BillIDFormat);
                        Parameter.Add("CusotmerBillCount", CusotmerBillCount);
                        Parameter.Add("CreatedBy", CustomerID);
                        Parameter.Add("CreatedDate", CreateDate);
                        con.Execute(
                            "insertHairCutItemBillMasterPrimary",
                            Parameter,
                            commandType: CommandType.StoredProcedure,
                            commandTimeout: 0);
                        _httpContextAccessor?.HttpContext?.Session?.SetString("UniqueBillID", UniqueBillID.ToString());
                        _httpContextAccessor?.HttpContext?.Session?.SetString("CustomerBillID", CustomerBillID.ToString());

                        //HttpContext.Current.Session["UniqueBillID"] = UniqueBillID;
                        //HttpContext.Current.Session["CustomerBillID"] = CustomerBillID;
                    }
                }
                else
                {
                    var varUniqueBillID = DTHairCutItemBillMaster.Rows[0]["UniqueBillID"]?.ToString();
                    UniqueBillID = !string.IsNullOrWhiteSpace(varUniqueBillID) ? new Guid(varUniqueBillID) : Guid.Empty;

                    _httpContextAccessor?.HttpContext?.Session?.SetString("UniqueBillID", UniqueBillID.ToString());
                    _httpContextAccessor?.HttpContext?.Session?.SetString("CustomerBillID", CustomerBillID.ToString());

                    //HttpContext.Current.Session["UniqueBillID"] = UniqueBillID;
                    //HttpContext.Current.Session["CustomerBillID"] = CustomerBillID;
                }
                DataTable DTcountUniquBillidHairCutItemClientSideBillPrimary = new DataTable();
                int seatCount = 0;
                DataSet DS = new DataSet();
                con = DBConnection();
                SqlCommand cmd = new SqlCommand();
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.CommandTimeout = 0;
                cmd.Connection = con;
                cmd.CommandText = "countHairCutItemClientSideBillPrimaryByUniqueBillID";
                cmd.Parameters.AddWithValue("@SeatBookingDetailsID", SeatBookingDetailsID);
                SqlDataAdapter adp = new SqlDataAdapter(cmd);
                DS = new DataSet();
                adp.Fill(DS);
                DTcountUniquBillidHairCutItemClientSideBillPrimary = new DataTable();
                DataTable HairCut_Item_Bill_Master = new DataTable();
                DTcountUniquBillidHairCutItemClientSideBillPrimary = DS.Tables[0];
                HairCut_Item_Bill_Master = DS.Tables[1];

                if (DTcountUniquBillidHairCutItemClientSideBillPrimary.Rows.Count > 0)
                {
                    seatCount = Convert.ToInt32(DTcountUniquBillidHairCutItemClientSideBillPrimary.Rows[0]["SeatCount"]);
                }
                else
                {
                    seatCount = 0;
                }
                if (seatCount > HairCut_Item_Bill_Master.Rows.Count)
                {
                    using (con = DBConnection())
                    {
                        var SelectItemPrice = new DynamicParameters();
                        SelectItemPrice.Add("HairCut_Item_ID", HairCut_Item_ID);
                        var ItemPrice_Select = con.QuerySingle("selectHairCut_Item_Price", SelectItemPrice, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        Item_Price = Convert.ToDouble(ItemPrice_Select.HairCut_Item_Price);
                        Guid HairCut_Item_Customer_Unique_ID = Guid.NewGuid();
                        double GST = (double)18 / 100;
                        double HairCut_Item_CGST = (GST * Convert.ToDouble(Item_Price)) / 2;
                        double HairCut_Item_Taxable = Convert.ToDouble(Item_Price) - (HairCut_Item_CGST * 2);
                        DateTime Created_Date = DateTime.Now;

                        var varCreated_By = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
                        Guid Created_By = !string.IsNullOrWhiteSpace(varCreated_By) ?  new Guid(varCreated_By) : Guid.Empty;
                        
                        
                        var ParameterInsertHairCutItemCustomerBill = new DynamicParameters();
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_Customer_Unique_ID", HairCut_Item_Customer_Unique_ID);

                        var varUniqueBillID = _httpContextAccessor?.HttpContext?.Session?.GetString("UniqueBillID");


                        //if (Convert.ToString(HttpContext.Current.Session["UniqueBillID"]).Trim() == "")
                        if (string.IsNullOrWhiteSpace(varUniqueBillID))
                        {
                            ParameterInsertHairCutItemCustomerBill.Add("UniqueBillID", UniqueBillID);
                        }
                        else
                        {
                            UniqueBillID = new Guid(varUniqueBillID);
                            ParameterInsertHairCutItemCustomerBill.Add("UniqueBillID", UniqueBillID);
                        }
                        
                        var varCustomerBillID = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerBillID");

                        if (string.IsNullOrWhiteSpace(varCustomerBillID))
                        {
                            ParameterInsertHairCutItemCustomerBill.Add("CustomerBillID", CustomerBillID);
                        }
                        else
                        {
                            ParameterInsertHairCutItemCustomerBill.Add("CustomerBillID", varCustomerBillID);
                        }
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_ID", HairCut_Item_ID);
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_Quantity", 1);
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_Total", Item_Price);
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_CGST", HairCut_Item_CGST);
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_SGST", HairCut_Item_CGST);
                        ParameterInsertHairCutItemCustomerBill.Add("HairCut_Item_Taxable", HairCut_Item_Taxable);
                        ParameterInsertHairCutItemCustomerBill.Add("Created_Date", CreateDate);
                        ParameterInsertHairCutItemCustomerBill.Add("Created_By", CustomerID);
                        con.Execute("InsertHairCutItemClientSideBillPrimary", ParameterInsertHairCutItemCustomerBill, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    }
                    Message = "Success";
                }
                else
                {
                    Message = "Cart Item Full";
                }
                DataTable DTCartItems = new DataTable();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.ExecuteReader("getClientSideCartItems", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DTCartItems.Load(Reader);
                }
                listCartItems = convertDatatabletoList(DTCartItems);
                countUniqueBillID = Convert.ToInt32(DTCartItems.Rows[0]["TotalCartItemCount"]);

            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
                listCartItems = new List<Dictionary<string, object>>();
            }
            return Tuple.Create(Message, countUniqueBillID, listCartItems);
        }
        public Tuple<string, List<Dictionary<string, object>>, string> getCustomerCart()
        {
            string Message = string.Empty;
            List<Dictionary<string, object>> listCartItems = new List<Dictionary<string, object>>();
            DataTable DTCartItems = new DataTable();
            Guid CustomerID = Guid.Empty;
            Guid UniqueBillID = Guid.Empty;
            string itemSelectedOrNot = string.Empty;
            //_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
            var varCustomerID = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
            CustomerID = !string.IsNullOrWhiteSpace(varCustomerID) ? new Guid(varCustomerID) : Guid.Empty;
            var varUniqueBillID = _httpContextAccessor?.HttpContext?.Session?.GetString("UniqueBillID");
            UniqueBillID = !string.IsNullOrWhiteSpace(varUniqueBillID) ? new Guid(varUniqueBillID) : Guid.Empty;
            try
            {
                if (CustomerID == Guid.Empty)
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message, listCartItems, "");
                }

                if (UniqueBillID != Guid.Empty)
                {
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        Parameter.Add("UniqueBillID", UniqueBillID);
                        var Reader = con.ExecuteReader(
                            "getClientSideCartItemsByBill",
                            Parameter,
                            commandType: CommandType.StoredProcedure,
                            commandTimeout: 0);
                        DTCartItems.Load(Reader);
                    }
                }
                if (DTCartItems.Rows.Count == 0)
                {
                    var response = checkCustomerSelectedSeatOrNot();
                    itemSelectedOrNot = response.Item1;
                }

                listCartItems = convertDatatabletoList(DTCartItems);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
                listCartItems = new List<Dictionary<string, object>>();
            }
            return Tuple.Create(Message, listCartItems, itemSelectedOrNot);
        }
        // Confirmed booking info (haircut item name, date/time) survives even after the
        // session cart is cleared, since it is looked up by UniqueBillID rather than the live cart.
        // Cancels one of this customer's own upcoming bookings. Returns "Cancelled", "TooLate" (the visit
        // has already started, or is inside the cut-off set by BookingCancellation:MinutesBefore, which is
        // 0 by default: a booking can be cancelled until its time starts), "NotFound", "Session Expired" or "Error".
        public string cancelCustomerBooking(Guid bookingId)
        {
            try
            {
                Guid CustomerID = getSessionvalueCustomerID();
                if (CustomerID == Guid.Empty) return "Session Expired";
                if (bookingId == Guid.Empty) return "NotFound";
                var minutes = _configuration.GetValue("BookingCancellation:MinutesBefore", 0);
                using var db = DBConnection();
                var result = db.QuerySingle<string>("dbo.CancelCustomerBooking", new
                {
                    CustomerID,
                    SeatBookingDetailsID = bookingId,
                    NowLocal = CustomerBookingRules.Now,
                    MinimumMinutes = Math.Max(0, minutes)
                }, commandType: CommandType.StoredProcedure, commandTimeout: 15);
                return result;
            }
            catch (Exception ex)
            {
                new LogError().Error(ex);
                return "Error";
            }
        }
        public Tuple<string, List<Dictionary<string, object>>> getCustomerBookingDetails()
        {
            string Message = string.Empty;
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            try
            {
                Guid CustomerID = getSessionvalueCustomerID();
                if (CustomerID == Guid.Empty)
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message, list);
                }

                //Guid UniqueBillID = getSessionvalueUniqueBillID();
                //if (UniqueBillID == Guid.Empty)
                //{
                //    DataTable DTCustomerMasterPrimary = new DataTable();
                //    using (con = DBConnection())
                //    {
                //        var Parameter = new DynamicParameters();
                //        Parameter.Add("CustomerID", CustomerID);
                //        var Reader = con.ExecuteReader("getClientBillMasterByCustomerID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                //        DTCustomerMasterPrimary.Load(Reader);
                //    }
                //    if (DTCustomerMasterPrimary.Rows.Count > 0)
                //    {
                //        Guid.TryParse(DTCustomerMasterPrimary.Rows[0]["UniqueBillID"]?.ToString(), out UniqueBillID);
                //    }
                //}

                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.ExecuteReader("getCustomerBookingInformation", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DT.Load(Reader);
                }
                // If no rows yet, retry with Guid.Empty so the SP can return any booking for this CustomerID.
                //if (DT.Rows.Count == 0 && UniqueBillID != Guid.Empty)
                //{
                //    DataTable DTFallback = new DataTable();
                //    try
                //    {
                //        using (con = DBConnection())
                //        {
                //            var Parameter = new DynamicParameters();
                //            Parameter.Add("CustomerID", CustomerID);
                //            Parameter.Add("UniqueBillID", Guid.Empty);
                //            var Reader = con.ExecuteReader("getCustomerBookingInformation", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                //            DTFallback.Load(Reader);
                //        }
                //        if (DTFallback.Rows.Count > 0) DT = DTFallback;
                //    }
                //    catch { }
                //}
                list = convertDatatabletoList(DT);
                AttachSalonNames(list);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(Message, list);
        }
        // Each booking carries the name of the salon it is at, so My Bookings, the ticket and the
        // reminders show the right salon. The list still loads if the names cannot be read.
        private void AttachSalonNames(List<Dictionary<string, object>> bookings)
        {
            try
            {
                var ids = bookings
                    .Select(booking => booking.TryGetValue("SeatBookingDetailsID", out var value) && Guid.TryParse(Convert.ToString(value), out var id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty).Distinct().ToArray();
                if (ids.Length == 0) return;
                using var db = DBConnection();
                var salons = BookingSalonNames.Load(db, ids);
                foreach (var booking in bookings)
                {
                    if (booking.TryGetValue("SeatBookingDetailsID", out var value) && Guid.TryParse(Convert.ToString(value), out var id)
                        && salons.TryGetValue(id, out var salon))
                    {
                        booking["SalonName"] = salon.SalonName;
                        booking["SalonMasterID"] = salon.SalonMasterID;
                    }
                }
            }
            catch (Exception ex)
            {
                new LogError().Error(ex);
            }
        }
        public Tuple<string> checkCustomerSelectedSeatOrNot()
        {
            string Message = string.Empty;
            DataTable DT = new DataTable();
            Guid CustomerID = Guid.Empty;
            try
            {
                var varCustomerID = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
                CustomerID = !string.IsNullOrWhiteSpace(varCustomerID) ? Guid.Parse(varCustomerID) : Guid.Empty;

                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.ExecuteReader("checkCustomerSelectedSeatOrNot", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DT.Load(Reader);
                }
                if (DT.Rows.Count == 0)
                {
                    Message = "Not Selected";
                }
                else
                {
                    Message = "Selected";
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Tuple.Create(Message);
        }
	public CustomerReservationStore ReservationStore()
	{
		return new CustomerReservationStore(_configuration);
	}

	public Guid CustomerID()
	{
		return getSessionvalueCustomerID();
	}

        private Guid getSessionvalueCustomerID()
        {
            Guid CustomerID = Guid.Empty;
            try
            {
                var varCustomerID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID"));
                CustomerID = !string.IsNullOrEmpty(varCustomerID) ? new Guid(varCustomerID) : Guid.Empty;
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
            }   
            
            return CustomerID;
        }
        
        private Guid getSessionvalueUniqueBillID()
        {
            Guid UniqueBillID = Guid.Empty;
            try
            {
                var varUniqueBillID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("UniqueBillID"));
                UniqueBillID = !string.IsNullOrEmpty(varUniqueBillID) ? new Guid(varUniqueBillID) : Guid.Empty;
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
            }

            return UniqueBillID;
        }
        public Tuple<string, int, List<Dictionary<string, object>>> removeClientSideCartItem(AddtoCartModal modal)
        {
            string Message = string.Empty;
            int countUniqueBillID = 0;
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            try
            {
                Guid CustomerID = getSessionvalueCustomerID();
                if (CustomerID == Guid.Empty)
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message, countUniqueBillID, list);
                }
                Message = "Success";
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    Parameter.Add("seatCount", modal.seatCount);
                    con.Execute("deleteClientSideCartItem", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                }
                DataTable DTCartItems = new DataTable();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.ExecuteReader("getClientSideCartItems", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DTCartItems.Load(Reader);
                }
                list = convertDatatabletoList(DTCartItems);
                if (DTCartItems.Rows.Count > 0)
                {
                    countUniqueBillID = Convert.ToInt32(DTCartItems.Rows[0]["TotalCartItemCount"]);
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
                list = new List<Dictionary<string, object>>();
            }
            return Tuple.Create(Message, countUniqueBillID, list);
        }
        public Tuple<string, int, List<Dictionary<string, object>>> getClientSideCartItemPageLoad()
        {
            string Message = string.Empty;
            int countUniqueBillID = 0;
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            try
            {
                Guid CustomerID = Guid.Empty;
                if (getSessionvalueCustomerID() != Guid.Empty)
                {
                    CustomerID = getSessionvalueCustomerID();
                    DataTable DTCartItems = new DataTable();
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader("getClientSideCartItemPageLoad", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTCartItems.Load(Reader);
                    }
                    list = convertDatatabletoList(DTCartItems);
                    if (DTCartItems.Rows.Count > 0)
                    {
                        countUniqueBillID = Convert.ToInt32(DTCartItems.Rows[0]["TotalCartItemCount"]);
                    }
                    Message = "Success";
                }
                else
                {
                    list = new List<Dictionary<string, object>>();
                    countUniqueBillID = 0;
                    Message = "Empty";
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
                list = new List<Dictionary<string, object>>();
            }
            return Tuple.Create(Message, countUniqueBillID, list);
        }
        public List<Dictionary<string, object>> convertDatatabletoList(DataTable DT)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            Dictionary<string, object> dict = new Dictionary<string, object>();

            try
            {
                foreach (DataRow row in DT.Rows)
                {
                    dict = new Dictionary<string, object>();
                    foreach (DataColumn col in DT.Columns)
                    {

                        dict.Add(col.ColumnName, row[col]);
                    }
                    list.Add(dict);
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
            }
            return list;
        }
        public List<Dictionary<string, object>> getHairCutItemName(string HairCutItemName)
        {
            List<Dictionary<string, object>> listGetHairCutItemNameCode = new List<Dictionary<string, object>>();
            DataTable DTGetHairCutItemNameCode = new DataTable();
            try
            {
                using (con = DBConnection())
                {
                    var ParameterGetHairCutItemNameCode = new DynamicParameters();
                    ParameterGetHairCutItemNameCode.Add("HairCutItemName", HairCutItemName);
                    var ReaderGetHairCutItemNameCode = con.ExecuteReader("AutocompleteGetHairCutItemByName", ParameterGetHairCutItemNameCode, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DTGetHairCutItemNameCode = new DataTable();
                    DTGetHairCutItemNameCode.Load(ReaderGetHairCutItemNameCode);
                    listGetHairCutItemNameCode = convertDatatabletoList(DTGetHairCutItemNameCode);
                }
                return listGetHairCutItemNameCode;
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                listGetHairCutItemNameCode = new List<Dictionary<string, object>>();
                return listGetHairCutItemNameCode;
            }
        }
        public Tuple<string, List<Dictionary<string, object>>> getSearchHairCutItemAutoComplete(Guid HairCut_Item_ID)
        {
            List<Dictionary<string, object>> listGetHairCutItemNameCode = new List<Dictionary<string, object>>();
            DataTable DTGetHairCutItemNameCode = new DataTable();
            string Message = string.Empty;
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("HairCut_Item_ID", HairCut_Item_ID);
                    var ReaderGetHairCutItemNameCode = con.ExecuteReader("getSearchHairCutItemAutoComplete", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DTGetHairCutItemNameCode = new DataTable();
                    DTGetHairCutItemNameCode.Load(ReaderGetHairCutItemNameCode);
                    listGetHairCutItemNameCode = convertDatatabletoList(DTGetHairCutItemNameCode);
                }
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                listGetHairCutItemNameCode = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(Message, listGetHairCutItemNameCode);
        }
        public Tuple<string, List<Dictionary<string, object>>> getHairCutItemListByName(string HairCut_Item_Name)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            string Message = string.Empty;
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("HairCut_Item_Name", HairCut_Item_Name);
                    var Reader = con.ExecuteReader("getHairCutItemListByName", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DT = new DataTable();
                    DT.Load(Reader);
                }
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(Message, list);
        }
        public Tuple<string, List<Dictionary<string, object>>, int, List<Dictionary<string, object>>, List<Dictionary<string, object>>> getSeatTimeAllocation() => getSeatTimeAllocation(null);

        public Tuple<string, List<Dictionary<string, object>>, int, List<Dictionary<string, object>>, List<Dictionary<string, object>>> getSeatTimeAllocation(DateTime? requestedBookingDate, Guid? requestedSalonID = null)
        {
            string Message = string.Empty;
            DataTable DT = new DataTable();
            DataTable DTSelectedTimeAllocation = new DataTable();
            DataTable DTSeatBookingDetails = new DataTable();
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> listSeatBookingDetail = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> listSelectedTimeAllocation = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> listDateValues = new List<Dictionary<string, object>>();
            string[] dateArray = new string[4];
            int SeatBookingDetailsCount = 0;
            string BookingDate = string.Empty;
            bool showTomorrowOnly = false;
            DateTime salonNow = CustomerBookingRules.Now;
            try
            {
                string today = salonNow.ToString("dd-MMM");
                string tomorrow = salonNow.Date.AddDays(1).ToString("dd-MMM");
                string todayDayOftheWeek = salonNow.ToString("dddd");
                string tomorrowDayOftheWeek = salonNow.Date.AddDays(1).ToString("dddd");

                dateArray[0] = today;
                dateArray[1] = tomorrow;

                Guid CustomerID = Guid.Empty;
                Guid SeatBookingDetailsID = Guid.Empty;
                Guid? salonID = null;
                bool BookingAvailableStatus;
                string TodayBooking = string.Empty;
                var allowedTimes = new SalonBookableTimes(new HashSet<Guid>(), new Dictionary<DateTime, HashSet<Guid>>());
                bool AllowedOn(DateTime day, DataRow row) => allowedTimes.IsAllowed(day, (Guid)row["TimeAllocationID"]);
                if (getSessionvalueCustomerID() != Guid.Empty)
                {
                    CustomerID = getSessionvalueCustomerID();
                }
                else
                {
                    Message = "Session Expired";
                }
                using (con = DBConnection())
                {
                    // The slot list and each salon's bookable times change rarely, so
                    // reuse them briefly. Cached copies are cloned because the code
                    // below removes rows and adds columns.
                    if (!SlotCache.TryGetValue("slots", out DataTable? cachedSlots) || cachedSlots == null)
                    {
                        var Reader = con.ExecuteReader("getSeatTimeAllocation", commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        cachedSlots = new DataTable();
                        cachedSlots.Load(Reader);
                        Reader.Close();
                        SlotCache.Set("slots", cachedSlots, SlotCacheTtl);
                    }
                    DT = cachedSlots.Copy();
                    salonID = requestedSalonID ?? con.QueryFirstOrDefault<Guid?>(
                        "SELECT TOP(1) SalonMasterID FROM dbo.SeatBookingDetails WHERE CustomerID=@CustomerID ORDER BY CreatedOn DESC,SeatBookingDetailsID",
                        new { CustomerID });
                    var allowedKey = "allowed-by-date:" + salonID;
                    if (!SlotCache.TryGetValue(allowedKey, out SalonBookableTimes? cachedAllowed) || cachedAllowed == null)
                    {
                        var daily = con.Query<Guid>("""
                            SELECT a.TimeAllocationID FROM dbo.SalonBookableTime a
                            JOIN dbo.SalonMaster s ON s.SalonMasterID=a.SalonMasterID AND s.IsActive=1
                            WHERE a.SalonMasterID=@salonID
                            """, new { salonID }).ToHashSet();
                        // A date with its own times (even none: closed) uses only those; other dates use the daily times.
                        var byDate = new Dictionary<DateTime, HashSet<Guid>>();
                        var firstDay = salonNow.Date;
                        foreach (var day in con.Query<DateTime>("""
                            SELECT o.BookingDate FROM dbo.SalonTimingDateOverride o
                            JOIN dbo.SalonMaster s ON s.SalonMasterID=o.SalonMasterID AND s.IsActive=1
                            WHERE o.SalonMasterID=@salonID AND o.BookingDate>=@firstDay
                            """, new { salonID, firstDay })) byDate[day.Date] = new HashSet<Guid>();
                        foreach (var dated in con.Query<DatedBookableTime>("""
                            SELECT d.BookingDate, d.TimeAllocationID FROM dbo.SalonBookableTimeDate d
                            WHERE d.SalonMasterID=@salonID AND d.BookingDate>=@firstDay
                            """, new { salonID, firstDay }))
                            if (byDate.TryGetValue(dated.BookingDate.Date, out var times)) times.Add(dated.TimeAllocationID);
                        cachedAllowed = new SalonBookableTimes(daily, byDate);
                        SlotCache.Set(allowedKey, cachedAllowed, SlotCacheTtl);
                    }
                    allowedTimes = cachedAllowed;
                    DataColumn column = new DataColumn();
                    column.DataType = typeof(string);
                    column.ColumnName = "EnableDisable";
                    DT.Columns.Add(column);
                    DataColumn bookedColumn = new DataColumn("BookedByOtherCustomer", typeof(bool));
                    bookedColumn.DefaultValue = false;
                    DT.Columns.Add(bookedColumn);
                    TimeSpan currentTime = salonNow.TimeOfDay;
                    // No fixed evening cutoff: each of today's times stays open until it starts, and the
                    // next day is offered once none is left (below).
                    if (todayDayOftheWeek == "Friday")
                    {
                        TodayBooking = "Completed";
                        if (tomorrowDayOftheWeek == "Friday")
                        {
                            tomorrow = salonNow.Date.AddDays(2).ToString("dd-MMM");
                            dateArray[0] = tomorrow;
                            BookingDate = salonNow.Date.AddDays(2).ToString();
                        }
                        else
                        {
                            dateArray[0] = tomorrow;
                            BookingDate = salonNow.Date.AddDays(1).ToString();
                        }

                    }
                    else
                    {
                        TodayBooking = "Not Completed";
                        if (todayDayOftheWeek == "Friday")
                        {
                            today = salonNow.Date.AddDays(1).ToString("dd-MMM");
                            dateArray[0] = today;
                            BookingDate = salonNow.Date.AddDays(1).ToString();
                        }
                        else
                        {
                            BookingDate = salonNow.Date.ToString();
                        }
                    }
                    if (requestedBookingDate.HasValue)
                    {
                        BookingDate = requestedBookingDate.Value.Date.ToString();
                        TodayBooking = requestedBookingDate.Value.Date == salonNow.Date ? "Not Completed" : "Completed";
                    }
                    var bookingDay = Convert.ToDateTime(BookingDate).Date;
                    for (int i = 0; i < DT.Rows.Count; i++)
                    {
                        TimeSpan FullTiming;
                        if (!CustomerBookingRules.TryReadSlotTime(DT.Rows[i]["FullTiming"], out FullTiming)
                            || !AllowedOn(bookingDay, DT.Rows[i]))
                        {
                            DT.Rows[i]["EnableDisable"] = "Disable";
                            continue;
                        }
                        if (CustomerBookingRules.HasPassed(FullTiming, currentTime) && TodayBooking == "Not Completed")
                        {
                            DT.Rows[i]["EnableDisable"] = "Disable";
                        }
                        else
                        {
                            BookingAvailableStatus = Convert.ToBoolean(DT.Rows[i]["BookingAvailableStatus"]);
                            if (BookingAvailableStatus == true)
                            {
                                DT.Rows[i]["EnableDisable"] = "Enable";
                            }
                            else
                            {
                                DT.Rows[i]["EnableDisable"] = "Disable";
                            }

                        }
                    }

                    // If every slot for today has passed, show tomorrow's slots from the morning.
                    if (!requestedBookingDate.HasValue && TodayBooking == "Not Completed" &&
                        !DT.AsEnumerable().Any(row => row["EnableDisable"].ToString() == "Enable"))
                    {
                        TodayBooking = "Completed";
                        showTomorrowOnly = true;
                        dateArray[0] = tomorrow;
                        BookingDate = salonNow.Date.AddDays(1).ToString();
                        if (Convert.ToDateTime(BookingDate).DayOfWeek == DayOfWeek.Friday)
                            BookingDate = salonNow.Date.AddDays(2).ToString();

                        var tomorrowDay = Convert.ToDateTime(BookingDate).Date;
                        for (int i = 0; i < DT.Rows.Count; i++)
                        {
                            BookingAvailableStatus = Convert.ToBoolean(DT.Rows[i]["BookingAvailableStatus"]);
                            DT.Rows[i]["EnableDisable"] = BookingAvailableStatus
                                && AllowedOn(tomorrowDay, DT.Rows[i])
                                && CustomerBookingRules.TryReadSlotTime(DT.Rows[i]["FullTiming"], out _) ? "Enable" : "Disable";
                        }
                    }

                    list = convertDatatabletoList(DT);

                    // Reuse this connection instead of opening another one.
                    var seatParameter = new DynamicParameters();
                    seatParameter.Add("CustomerID", CustomerID);
                    var seatReader = con.ExecuteReader("checkcustomerIDSeatBookingDetails", seatParameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DTSeatBookingDetails = new DataTable();
                    DTSeatBookingDetails.Load(seatReader);
                    DTSeatBookingDetails = NewestOpenBooking(DTSeatBookingDetails);
                    if (DTSeatBookingDetails.Rows.Count > 0)
                    {
                        SeatBookingDetailsCount = Convert.ToInt32(DTSeatBookingDetails.Rows[0]["SeatCount"]);
                        _httpContextAccessor?.HttpContext?.Session?.SetString("SeatBookingDetailsID", DTSeatBookingDetails.Rows[0]["SeatBookingDetailsID"].ToString());
                        SeatBookingDetailsID = new Guid(DTSeatBookingDetails.Rows[0]["SeatBookingDetailsID"].ToString());
                    }
                }
                // Fetch occupied IDs for one day at the chosen salon only. Include the
                // customer's confirmed bookings at any salon, so they cannot choose a
                // time they already have and apps do not need full booking history.
                // Match the reservation conflict rules, including billed bookings
                // and the ten-minute hold, while preserving the editable draft.
                DataTable LoadOccupiedTimes(DateTime day)
                {
                    var table = new DataTable();
                    using (con = DBConnection())
                    {
                        var occupied = con.ExecuteReader("""
                            SELECT DISTINCT CT.TimeAllocationID
                            FROM dbo.CustomerTimeSelection CT
                            INNER JOIN dbo.SeatBookingDetails SB
                                ON SB.SeatBookingDetailsID = CT.SeatBookingDetailsID
                            CROSS APPLY (SELECT CASE WHEN SB.BookingStatusMasterID = 2 OR EXISTS
                                (SELECT 1 FROM dbo.HairCut_Item_Bill_Master B
                                 WHERE B.SeatBookingDetailsID = SB.SeatBookingDetailsID
                                   AND ISNULL(B.IsDeleted, 0) = 0) THEN 1 ELSE 0 END AS Confirmed) Booking
                            WHERE SB.BookingDate >= @BookingDate
                              AND SB.BookingDate < DATEADD(DAY, 1, @BookingDate)
                              AND (Booking.Confirmed = 1
                                OR (CT.CreatedOn >= DATEADD(MINUTE, -10, GETDATE())
                                    AND SB.SeatBookingDetailsID <> @CurrentSeatBookingDetailsID))
                              AND (SB.SalonMasterID = @SalonID OR SB.SalonMasterID IS NULL OR @SalonID IS NULL
                                OR (SB.CustomerID = @CustomerID AND Booking.Confirmed = 1));
                            """, new
                        {
                            BookingDate = day.Date,
                            CurrentSeatBookingDetailsID = SeatBookingDetailsID,
                            SalonID = salonID,
                            CustomerID
                        }, commandTimeout: 10);
                        table.Load(occupied);
                    }
                    return table;
                }
                HashSet<string> OccupiedIds(DataTable table) => new HashSet<string>(
                    table.AsEnumerable().Select(row => row["TimeAllocationID"].ToString() ?? string.Empty),
                    StringComparer.OrdinalIgnoreCase);
                bool IsBookableOnFutureDay(DateTime day, DataRow row) => Convert.ToBoolean(row["BookingAvailableStatus"])
                    && AllowedOn(day, row)
                    && CustomerBookingRules.TryReadSlotTime(row["FullTiming"], out _);
                bool HasFreeTime(HashSet<string> occupiedIds, Func<DataRow, bool> isOpen) => DT.AsEnumerable()
                    .Any(row => isOpen(row) && !occupiedIds.Contains(row["TimeAllocationID"].ToString() ?? string.Empty));

                DTSelectedTimeAllocation = LoadOccupiedTimes(Convert.ToDateTime(BookingDate));
                var bookedIds = OccupiedIds(DTSelectedTimeAllocation);
                // Customers can only book the first listed day. When every open
                // time on it is already booked or held by other customers, move
                // to the next day that still has a free time instead of showing
                // an empty list the customer cannot leave.
                if (!requestedBookingDate.HasValue && DT.Rows.Count > 0 && allowedTimes.HasAnyTimes
                    && !HasFreeTime(bookedIds, row => row["EnableDisable"].ToString() == "Enable"))
                {
                    for (DateTime nextDay = Convert.ToDateTime(BookingDate).Date.AddDays(1);
                         nextDay <= salonNow.Date.AddDays(CustomerBookingRules.MaxAdvanceDays); nextDay = nextDay.AddDays(1))
                    {
                        if (nextDay.DayOfWeek == DayOfWeek.Friday) continue;
                        var nextOccupied = LoadOccupiedTimes(nextDay);
                        var nextBookedIds = OccupiedIds(nextOccupied);
                        if (!HasFreeTime(nextBookedIds, row => IsBookableOnFutureDay(nextDay, row))) continue;
                        BookingDate = nextDay.ToString();
                        foreach (DataRow row in DT.Rows)
                            row["EnableDisable"] = IsBookableOnFutureDay(nextDay, row) ? "Enable" : "Disable";
                        DTSelectedTimeAllocation = nextOccupied;
                        bookedIds = nextBookedIds;
                        break;
                    }
                }
                // List only the times this salon offers on the date being shown.
                var shownDay = Convert.ToDateTime(BookingDate).Date;
                foreach (var row in DT.AsEnumerable().ToArray())
                    if (!AllowedOn(shownDay, row)) DT.Rows.Remove(row);
                foreach (DataRow timeAllocation in DT.Rows)
                {
                    if (bookedIds.Contains(timeAllocation["TimeAllocationID"].ToString() ?? string.Empty))
                    {
                        timeAllocation["EnableDisable"] = "Disable";
                        timeAllocation["BookedByOtherCustomer"] = true;
                    }
                }
                if (bookedIds.Count == 0) SeatBookingDetailsCount = 0;
                listSelectedTimeAllocation = convertDatatabletoList(DTSelectedTimeAllocation);
                list = convertDatatabletoList(DT);
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            dateArray[2] = BookingDate;
            DataTable DTdateValues = new DataTable();
            DTdateValues.Columns.Add("Date",typeof(string));
            DTdateValues.Columns.Add("Day",typeof(string));
            DTdateValues.Columns.Add("Month",typeof(string));
            DTdateValues.Columns.Add("Year",typeof(string));
            DTdateValues.Columns.Add("FullDate",typeof(string));
            // The times returned above belong to the first date. Always start the list on
            // that date, including an explicitly requested one, so the two never disagree.
            DateTime firstDate = salonNow.Date;
            if (DateTime.TryParse(BookingDate, out var effectiveDate))
                firstDate = effectiveDate.Date;
            else if (showTomorrowOnly)
                firstDate = firstDate.AddDays(1);
            // Offer the next ListedDates bookable dates (Fridays are closed), inside the booking window.
            for (int i = 0; DTdateValues.Rows.Count < CustomerBookingRules.ListedDates; i++)
            {
                DateTime date = firstDate.AddDays(i);
                if (date > salonNow.Date.AddDays(CustomerBookingRules.MaxAdvanceDays)) break;

                string day = date.DayOfWeek.ToString();   // Monday
                string month = date.ToString("MMMM");     // January
                string fullDate = date.ToString("dd");
                string year = date.ToString("yyyy");
                string FullDate = date.ToString("yyyy-MM-dd");
                if(day != "Friday")
                {
                    DTdateValues.Rows.Add(fullDate, day, month,year, FullDate);
                }
            }
            listDateValues = convertDatatabletoList(DTdateValues);


            return Tuple.Create(Message, list, SeatBookingDetailsCount, listSelectedTimeAllocation, listDateValues);
        }
        // A cancelled booking goes back to the open status, so a customer can have several open rows. The
        // newest is the booking in use; the rest are left alone. Without this the app and the server could
        // each pick a different row, and a service was added to a booking other than the one being reviewed.
        private DataTable NewestOpenBooking(DataTable open)
        {
            if (open.Rows.Count < 2 || !open.Columns.Contains("SeatBookingDetailsID")) return open;
            var ids = open.AsEnumerable().Select(row => Guid.Parse(row["SeatBookingDetailsID"].ToString()!)).ToArray();
            Guid? newest;
            using (var db = DBConnection())
            {
                newest = db.QueryFirstOrDefault<Guid?>(
                    "SELECT TOP(1) SeatBookingDetailsID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID IN @ids ORDER BY CreatedOn DESC, SeatBookingDetailsID",
                    new { ids });
            }
            if (newest is null) return open;
            var only = open.Clone();
            foreach (var row in open.AsEnumerable().Where(row => Guid.Parse(row["SeatBookingDetailsID"].ToString()!) == newest.Value))
                only.ImportRow(row);
            return only;
        }

        public Tuple<string, int, List<Dictionary<string, object>>, List<string>> insertupdateSeatBookingDetails(int SeatCount, DateTime BookingDate, Guid SalonMasterID)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            DataTable DTSeatBookingDetails = new DataTable();
            DataTable DTCustomerTimeSelection = new DataTable();
            List<string> TimeAllocationIDList = new List<string>();
            string Message = "";
            Guid CustomerID = Guid.Empty;
            if (getSessionvalueCustomerID() != Guid.Empty)
            {
                CustomerID = getSessionvalueCustomerID();
            }
            else
            {
                Message = "Session Expired";
            }
            Guid SeatBookingDetailsID = Guid.Empty;
            if (Message == "")
            {
                try
                {
                    if (SalonMasterID == Guid.Empty)
                    {
                        return Tuple.Create("Salon Required", SeatCount, list, TimeAllocationIDList);
                    }

                    using (con = DBConnection())
                    {
                        var activeSalonCount = con.ExecuteScalar<int>(
                            "SELECT COUNT(1) FROM dbo.SalonMaster WHERE SalonMasterID = @SalonMasterID AND IsActive = 1",
                            new { SalonMasterID });
                        if (activeSalonCount == 0)
                        {
                            return Tuple.Create("Invalid Salon", SeatCount, list, TimeAllocationIDList);
                        }
                    }

                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader("checkcustomerIDSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTSeatBookingDetails = new DataTable();
                        DTSeatBookingDetails.Load(Reader);
                        DTSeatBookingDetails = NewestOpenBooking(DTSeatBookingDetails);
                    }
                    if (DTSeatBookingDetails.Rows.Count == 0)
                    {
                        SeatBookingDetailsID = Guid.NewGuid();
                        _httpContextAccessor?.HttpContext?.Session?.SetString("SeatBookingDetailsID", SeatBookingDetailsID.ToString());
                        using (con = DBConnection())
                        {
                            var Parameter = new DynamicParameters();
                            Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                            Parameter.Add("CustomerID", CustomerID);
                            Parameter.Add("SeatCount", SeatCount);
                            Parameter.Add("BookingStatusMasterID", 1);
                            Parameter.Add("BookingDate", BookingDate);
                            Parameter.Add("CreatedOn", DateTime.Now);
                            con.Execute("insertSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        }
                    }
                    else if (DTSeatBookingDetails.Rows.Count == 1)
                    {
                        // An existing row is only a still-editable draft of THIS SAME booking
                        // if its date matches what's being submitted. A pending row for a
                        // different date is an already-confirmed, not-yet-billed appointment
                        // (BookingStatusMasterID stays 1 until staff bills it) - reusing it here
                        // would silently move that appointment's date and delete its time slot,
                        // making it look available to other customers even though it's booked.
                        bool isSameDraft = DTSeatBookingDetails.Columns.Contains("BookingDate") &&
                            DateTime.TryParse(DTSeatBookingDetails.Rows[0]["BookingDate"]?.ToString(), out var existingBookingDate) &&
                            existingBookingDate.Date == BookingDate.Date;

                        if (!isSameDraft)
                        {
                            SeatBookingDetailsID = new Guid(DTSeatBookingDetails.Rows[0]["SeatBookingDetailsID"].ToString());
                            _httpContextAccessor?.HttpContext?.Session?.SetString("SeatBookingDetailsID", SeatBookingDetailsID.ToString());
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                Parameter.Add("SeatCount", SeatCount);
                                Parameter.Add("BookingDate", BookingDate);
                                Parameter.Add("CreatedOn", DateTime.Now);
                                con.Execute("updateSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                            }
                            // Moving the booking to another date starts a fresh choice of time. Without this the
                            // time picked for the old date follows the booking (8 AM on the 23rd became 8 AM on
                            // the 21st). The procedure only touches times of a booking still being chosen.
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                Parameter.Add("CustomerID", CustomerID);
                                con.Execute("deleteCustomerTimeSelectionBySeatBookingDetailsID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                            }
                        }
                        else
                        {
                            SeatBookingDetailsID = new Guid(DTSeatBookingDetails.Rows[0]["SeatBookingDetailsID"].ToString());
                            _httpContextAccessor?.HttpContext?.Session?.SetString("SeatBookingDetailsID", SeatBookingDetailsID.ToString());
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                Parameter.Add("SeatCount", SeatCount);
                                Parameter.Add("BookingDate", BookingDate);
                                Parameter.Add("CreatedOn", DateTime.Now);
                                con.Execute("updateSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                            }
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                Parameter.Add("CustomerID", CustomerID);
                                DTCustomerTimeSelection = new DataTable();
                                var Reader = con.ExecuteReader(
                                    "getCustomerTimeSelections",
                                    Parameter,
                                    commandType: CommandType.StoredProcedure,
                                    commandTimeout: 0);
                                DTCustomerTimeSelection.Load(Reader);
                            }
                            if (DTCustomerTimeSelection.Rows.Count > 0)
                            {
                                using (con = DBConnection())
                                {
                                    var Parameter = new DynamicParameters();
                                    Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                    Parameter.Add("CustomerID", CustomerID);
                                    con.Execute("deleteCustomerTimeSelectionBySeatBookingDetailsID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                                }
                            }
                        }
                    }
                    using (con = DBConnection())
                    {
                        con.Execute(
                            @"UPDATE dbo.SeatBookingDetails
                              SET SalonMasterID = @SalonMasterID
                              WHERE SeatBookingDetailsID = @SeatBookingDetailsID
                                AND CustomerID = @CustomerID",
                            new { SalonMasterID, SeatBookingDetailsID, CustomerID });
                    }
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        con.Execute("deleteCartItemByCustomerID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    }
                    list = new List<Dictionary<string, object>>();
                    list = convertDatatabletoList(DTCustomerTimeSelection);
                    Message = "Success";
                    for (int i = 0; i < DTCustomerTimeSelection.Rows.Count; i++)
                    {
                        TimeAllocationIDList.Add(DTCustomerTimeSelection.Rows[i]["TimeAllocationID"].ToString());
                    }
                }
                catch (Exception ex)
                {
                    LogError log = new LogError();
                    log.Error(ex);
                    list = new List<Dictionary<string, object>>();
                    Message = "Error";
                }
            }
            return Tuple.Create(Message, SeatCount, list, TimeAllocationIDList);
        }
        public Tuple<string, Guid, string> insertCustomerTimeSelection(Guid TimeAllocationID)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            string Message = "";
            Guid CustomerID = Guid.Empty;
            Guid SeatBookingDetailsID = Guid.Empty;
            Guid TimeSelectionID = Guid.NewGuid();
            int countseatsTimeSelection = 0;
            int seatCount = 0;
            DataTable DTTimeAllocation = new DataTable();
            string seatType = "";
            string isDeleteRequired = "";
            try
            {

                if (getSessionvalueCustomerID() != Guid.Empty)
                {
                    CustomerID = getSessionvalueCustomerID();
                    using(con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var seatbookingdetail = con.ExecuteReader("getSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTTimeAllocation = new DataTable();
                        DTTimeAllocation.Load(seatbookingdetail);
                        SeatBookingDetailsID = new Guid(DTTimeAllocation.Rows[0]["SeatBookingDetailsID"].ToString());
                    }
                    //SeatBookingDetailsID = getSessionvalueSeatBookingDetailsID();
                }
                else
                {
                    Message = "Session Expired";
                }
                if (Message == "")
                {

                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("TimeAllocationID", TimeAllocationID);
                        Parameter.Add("CustomerID", CustomerID);
                        Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                        // Only treat the slot as booked when the conflicting selection belongs to the
                        // same calendar date as the current customer's own booking. TimeAllocationID
                        // values are reused every day, so comparing without the date scope caused every
                        // slot to be reported as booked once any customer had ever picked that time.
                        var alreadySelected = con.ExecuteScalar<int>(
                            "countRecentConflictingTimeAllocation",
                            Parameter,
                            commandType: CommandType.StoredProcedure,
                            commandTimeout: 0);

                        if (alreadySelected > 0)
                        {
                            return Tuple.Create("Booked", TimeAllocationID, "");
                        }
                    }

                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader(
                            "getCustomerTimeSelections",
                            Parameter,
                            commandType: CommandType.StoredProcedure,
                            commandTimeout: 0);
                        DTTimeAllocation = new DataTable();
                        DTTimeAllocation.Load(Reader);
                        countseatsTimeSelection = Convert.ToInt32(DTTimeAllocation.Rows.Count);
                    }
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var count = con.QuerySingle("getSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        seatCount = count.SeatCount;
                    }
                    if (countseatsTimeSelection <= seatCount)
                    {
                        using (con = DBConnection())
                        {
                            var Parameter = new DynamicParameters();
                            Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                            Parameter.Add("CustomerID", CustomerID);
                            Parameter.Add("TimeAllocationID", TimeAllocationID);
                            var Reader = con.ExecuteReader("countCustomerTimeAllocation", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                            DT.Load(Reader);
                        }
                        if (DT.Rows.Count == 0)
                        {
                            using (con = DBConnection())
                            {
                                var Parameter = new DynamicParameters();
                                Parameter.Add("TimeSelectionID", TimeSelectionID);
                                Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                                Parameter.Add("CustomerID", CustomerID);
                                Parameter.Add("TimeAllocationID", TimeAllocationID);
                                con.Execute("insertCustomerTimeSelection", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                            }
                            isDeleteRequired = "True";
                        }
                        else
                        {
                            isDeleteRequired = "False";

                        }
                    }
                    if (countseatsTimeSelection == seatCount && isDeleteRequired == "True")
                    {
                        TimeSelectionID = new Guid(DTTimeAllocation.Rows[0]["TimeSelectionID"].ToString());
                        TimeAllocationID = new Guid(DTTimeAllocation.Rows[0]["TimeAllocationID"].ToString());
                        using (con = DBConnection())
                        {
                            var Parameter = new DynamicParameters();
                            Parameter.Add("TimeSelectionID", TimeSelectionID);
                            con.Execute("deleteCustomerTimeSelection", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        }
                        seatType = "Replace";
                    }

                    Message = "Success";

                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                list = new List<Dictionary<string, object>>();
                Message = "Error";
            }
            return Tuple.Create(Message, TimeAllocationID, seatType);
        }
        public Tuple<string, Guid> deleteCustomerTimeSelection(Guid TimeAllocationID)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DT = new DataTable();
            string Message = "";
            Guid CustomerID = Guid.Empty;
            Guid SeatBookingDetailsID = Guid.Empty;
            Guid TimeSelectionID = Guid.NewGuid();
            DataTable DTTimeAllocation = new DataTable();
            if (getSessionvalueCustomerID() != Guid.Empty)
            {
                CustomerID = getSessionvalueCustomerID();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var seatbookingdetail = con.ExecuteReader("getSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DataTable DTSeatBooking = new DataTable();
                    DTSeatBooking.Load(seatbookingdetail);
                    SeatBookingDetailsID = new Guid(DTSeatBooking.Rows[0]["SeatBookingDetailsID"].ToString());
                }
                //SeatBookingDetailsID = getSessionvalueSeatBookingDetailsID();
            }
            else
            {
                Message = "Session Expired";
            }
            if (Message == "")
            {
                try
                {
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                        Parameter.Add("TimeAllocationID", TimeAllocationID);
                        con.Execute("deleteCustomerTimeSelectionByTimeAllocationID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    }
                    Message = "Success";
                }
                catch (Exception ex)
                {
                    LogError log = new LogError();
                    log.Error(ex);
                    list = new List<Dictionary<string, object>>();
                    Message = "Error";
                }
            }
            return Tuple.Create(Message, TimeAllocationID);
        }
        public Tuple<string, string, int> goNextSeatSelection()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DTSeatBookingDetails = new DataTable();
            DataTable DTTimeSelection = new DataTable();
            string Message = "";
            string seatSelectionstatus = "";
            Guid CustomerID = Guid.Empty;
            Guid SeatBookingDetailsID = Guid.Empty;
            int SeatCount = 0;
            if (getSessionvalueCustomerID() != Guid.Empty)
            {
                CustomerID = getSessionvalueCustomerID();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("CustomerID", CustomerID);
                    var seatbookingdetail = con.ExecuteReader("getSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DataTable DTTimeAllocation = new DataTable();
                    DTTimeAllocation.Load(seatbookingdetail);
                    SeatBookingDetailsID = new Guid(DTTimeAllocation.Rows[0]["SeatBookingDetailsID"].ToString());
                }

                //SeatBookingDetailsID = getSessionvalueSeatBookingDetailsID();
            }
            else
            {
                Message = "Session Expired";
            }
            if (Message == "")
            {
                try
                {
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("SeatBookingDetailsID", SeatBookingDetailsID);
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader(
                            "getCustomerTimeSelections",
                            Parameter,
                            commandType: CommandType.StoredProcedure,
                            commandTimeout: 0);
                        DTTimeSelection = new DataTable();
                        DTTimeSelection.Load(Reader);
                    }
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader("getSeatBookingDetails", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTSeatBookingDetails = new DataTable();
                        DTSeatBookingDetails.Load(Reader);
                    }
                    SeatCount = Convert.ToInt32(DTSeatBookingDetails.Rows[0]["SeatCount"]);
                    if (DTTimeSelection.Rows.Count == SeatCount)
                    {
                        seatSelectionstatus = "Completed";
                    }
                    else if (DTTimeSelection.Rows.Count < SeatCount)
                    {
                        seatSelectionstatus = "Lower";
                    }
                    else if (DTTimeSelection.Rows.Count > SeatCount)
                    {
                        seatSelectionstatus = "Higher";
                    }
                    Message = "Success";
                }
                catch (Exception ex)
                {
                    LogError log = new LogError();
                    log.Error(ex);
                    list = new List<Dictionary<string, object>>();
                    Message = "Error";
                }
            }
            return Tuple.Create(Message, seatSelectionstatus, SeatCount);
        }
        public Tuple<string, List<Dictionary<string, object>>> loadSeatBookingDetailsDatewise(DateTime selectedDate)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            DataTable DTSeatBookingDetailsDatewise = new DataTable();
            DataTable DTTimeSelection = new DataTable();
            string Message = "";
            //Guid CustomerID = Guid.Empty;
            //Guid SeatBookingDetailsID = Guid.Empty;
            var SeatBookingDetailsID= Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID"));
            var CustomerID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID"));
            if (string.IsNullOrEmpty(CustomerID))
            {
                CustomerID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID"));
                SeatBookingDetailsID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID"));
            }
            else
            {
                Message = "Session Expired";
            }
            if (Message == "")
            {
                try
                {
                    DateTime selectedDateTo = Convert.ToDateTime(selectedDate.ToString("dd-MM-yyyy") + " 23:59:59");
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("selectedDateFrom", selectedDate);
                        Parameter.Add("selectedDateTo", selectedDate);
                        var Reader = con.ExecuteReader("loadSeatBookingDetailsDatewise", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTSeatBookingDetailsDatewise = new DataTable();
                        DTSeatBookingDetailsDatewise.Load(Reader);
                    }

                    Message = "Success";
                    list = new List<Dictionary<string, object>>();
                    list = convertDatatabletoList(DTSeatBookingDetailsDatewise);
                }
                catch (Exception ex)
                {
                    LogError log = new LogError();
                    log.Error(ex);
                    list = new List<Dictionary<string, object>>();
                    Message = "Error";
                }
            }
            return Tuple.Create(Message, list);
        }
        public Tuple<string> checkSeatCountCartItems()
        {
            string Message = string.Empty;
            try
            {
                Guid CustomerID = Guid.Empty;
                Guid SeatBookingDetailsID = Guid.Empty;
                Guid UniqueBillID = Guid.Empty;
                int cartSelectedcount = 0;

                
                var CustomerIDString = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
                if (!string.IsNullOrEmpty(CustomerIDString) && Guid.TryParse(CustomerIDString, out Guid parsedGuid))
                {
                    CustomerID = parsedGuid;
                }
                else
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message);
                }
                    var SeatBookingDetailsIDString = _httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID");
                if (!string.IsNullOrEmpty(SeatBookingDetailsIDString) && Guid.TryParse(SeatBookingDetailsIDString, out Guid parsedGuidstring))
                {
                    SeatBookingDetailsID = parsedGuidstring;
                }
                else
                {
                    Message = "Session Expired";
                    return Tuple.Create(Message);
                }

                //if (Convert.ToString(HttpContext.Current.Session["CustomerID"]).Trim() != "")
                //{
                //    CustomerID = new Guid(Convert.ToString(HttpContext.Current.Session["CustomerID"]).Trim());
                //    SeatBookingDetailsID = new Guid(Convert.ToString(HttpContext.Current.Session["SeatBookingDetailsID"]).Trim());
                //}
                //else
                //{
                //    Message = "Session Expired";
                //    return Tuple.Create(Message);
                //}
                DataTable DTcountUniquBillidHairCutItemClientSideBillPrimary = new DataTable();
                int seatCount = 0;
                DataSet DS = new DataSet();
                con = DBConnection();
                SqlCommand cmd = new SqlCommand();
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.CommandTimeout = 0;
                cmd.Connection = con;
                cmd.CommandText = "countHairCutItemClientSideBillPrimaryByUniqueBillID";
                cmd.Parameters.AddWithValue("@SeatBookingDetailsID", SeatBookingDetailsID);
                SqlDataAdapter adp = new SqlDataAdapter(cmd);
                DS = new DataSet();
                adp.Fill(DS);
                DTcountUniquBillidHairCutItemClientSideBillPrimary = new DataTable();
                DataTable HairCut_Item_Bill_Master = new DataTable();
                DTcountUniquBillidHairCutItemClientSideBillPrimary = DS.Tables[0];
                HairCut_Item_Bill_Master = DS.Tables[1];
                if (DTcountUniquBillidHairCutItemClientSideBillPrimary.Rows.Count > 0)
                {
                    seatCount = Convert.ToInt32(DTcountUniquBillidHairCutItemClientSideBillPrimary.Rows[0]["SeatCount"]);
                }
                cartSelectedcount = HairCut_Item_Bill_Master.Rows.Count;
                if (seatCount != cartSelectedcount)
                {
                    Message = "Cart is Not Full";
                }
                else
                {
                    Message = "Success";
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Tuple.Create(Message);
        }
	/// <summary>The first-booking offer for the signed-in customer. A problem hides the offer; it never blocks booking.</summary>
	// The phone the mobile app is running on; older apps and the website send none.
	private string? DeviceId() =>
		_httpContextAccessor?.HttpContext?.Request.Headers[BookingOffers.DeviceHeader].ToString();

	public BookingOfferQuote? getFirstBookingOffer(Guid? salonMasterID, bool review)
	{
		Guid customer = CustomerID();
		if (customer == Guid.Empty)
		{
			return null;
		}
		try
		{
			return ReservationStore().QuoteOffer(customer, getSessionvalueUniqueBillID(), salonMasterID, review, DeviceId());
		}
		catch (Exception ex)
		{
			new LogError().Error(ex);
			return BookingOfferQuote.Unavailable;
		}
	}

	public IReadOnlyList<CustomerBookingOffer>? getFirstBookingOfferBookings()
	{
		Guid customer = CustomerID();
		if (customer == Guid.Empty)
		{
			return null;
		}
		return ReservationStore().BookingOffersFor(customer);
	}

	public Tuple<string> clientSideCheckoutCartItem(AppoinmentModal.ReviewTimeSelectionRequest? request = null)
	{
		Guid guid = CustomerID();
		if (guid == Guid.Empty)
		{
			return Tuple.Create("Session Expired");
		}
		try
		{
			ReservationReply reservationReply = ReservationStore().Checkout(guid, getSessionvalueUniqueBillID(), request, DeviceId());
			return Tuple.Create(reservationReply.Item1);
		}
		catch (Exception ex)
		{
			new LogError().Error(ex);
			return Tuple.Create("Error");
		}
	}

        private string SelectInsertPrimaryToConstant(Guid UniqueBillID)
        {
            string Message = string.Empty;
            DataTable DtHairCutItemBillMaster = new DataTable();
            try
            {
                //Guid CustomerID = new Guid(Convert.ToString(HttpContext.Current.Session["CustomerID"]).Trim());
                var CustomerID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID"));
                //Guid SeatBookingDetailsID = new Guid(Convert.ToString(HttpContext.Current.Session["SeatBookingDetailsID"]).Trim());
                var SeatBookingDetailsID = Convert.ToString(_httpContextAccessor?.HttpContext?.Session?.GetString("SeatBookingDetailsID"));



                if (!string.IsNullOrEmpty(CustomerID))
                {
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("UniqueBillID", UniqueBillID);
                        Parameter.Add("CustomerID", CustomerID);
                        DtHairCutItemBillMaster = new DataTable();
                        var Reader = con.ExecuteReader("checkCountHairCutItemBillMaster", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DtHairCutItemBillMaster.Load(Reader);
                    }
                    if (DtHairCutItemBillMaster.Rows.Count == 0)
                    {
                        if (!Guid.TryParse(SeatBookingDetailsID, out var currentSeatBookingDetailsID) ||
                            !Guid.TryParse(CustomerID, out var currentCustomerID))
                        {
                            return "Time Slot Unavailable";
                        }

                        using (con = DBConnection())
                        {
                            using var transaction = con.BeginTransaction(IsolationLevel.Serializable);

                            // Lock each selected date/time until confirmation finishes. This
                            // prevents two simultaneous checkouts from confirming the same slot.
                            var selectedSlots = con.Query<CheckoutSlotLock>(
                                "getCheckoutSelectedSlots",
                                new
                                {
                                    SeatBookingDetailsID = currentSeatBookingDetailsID,
                                    CustomerID = currentCustomerID
                                },
                                transaction: transaction,
                                commandType: CommandType.StoredProcedure).ToList();

                            if (selectedSlots.Count == 0)
                            {
                                transaction.Rollback();
                                return "Time Slot Unavailable";
                            }

                            foreach (var slot in selectedSlots)
                            {
                                var lockResult = con.ExecuteScalar<int>(
                                    "acquireBookingSlotLock",
                                    new { Resource = $"InfinityHairArts:Slot:{slot.BookingDate:yyyyMMdd}:{slot.TimeAllocationID:D}" },
                                    transaction: transaction,
                                    commandType: CommandType.StoredProcedure);
                                if (lockResult < 0)
                                {
                                    throw new TimeoutException("Unable to lock the selected booking slot.");
                                }
                            }

                            var conflictCount = con.ExecuteScalar<int>(
                                "countConfirmedCheckoutSlotConflicts",
                                new
                                {
                                    SeatBookingDetailsID = currentSeatBookingDetailsID,
                                    CustomerID = currentCustomerID
                                },
                                transaction: transaction,
                                commandType: CommandType.StoredProcedure);

                            if (conflictCount > 0)
                            {
                                transaction.Rollback();
                                return "Time Slot Unavailable";
                            }

                            var insertParameter = new DynamicParameters();
                            insertParameter.Add("UniqueBillID", UniqueBillID);
                            con.Execute("SelectInsertPrimaryToConstant", insertParameter,
                                transaction: transaction, commandType: CommandType.StoredProcedure, commandTimeout: 0);

                            var statusParameter = new DynamicParameters();
                            statusParameter.Add("SeatBookingDetailsID", currentSeatBookingDetailsID);
                            statusParameter.Add("CustomerID", currentCustomerID);
                            statusParameter.Add("BookingStatusMasterID", 2);
                            con.Execute("updateBookingStatus", statusParameter,
                                transaction: transaction, commandType: CommandType.StoredProcedure, commandTimeout: 0);

                            con.Execute(
                                "deleteClientSideCartItemsByBill",
                                new
                                {
                                    UniqueBillID,
                                    CustomerID = currentCustomerID
                                },
                                transaction: transaction,
                                commandType: CommandType.StoredProcedure,
                                commandTimeout: 0);

                            transaction.Commit();
                        }

                        Message = "Success";
                    }

                    if (DtHairCutItemBillMaster.Rows.Count > 0)
                    {
                        Message = "Already Inserted";
                    }
                }
                else
                {
                    Message = "Session Expired";
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Message;
        }
        static int GenerateSecureRandomNumber()
        {

            try
            {
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                {
                    byte[] bytes = new byte[4];
                    rng.GetBytes(bytes);
                    int value = BitConverter.ToInt32(bytes, 0) & int.MaxValue; // Ensure positive number
                    return (value % 900000) + 100000; // Ensures a 6-digit number
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                return 0;
            }
        }
        public (string, int) getBillMasterUniqueBillIDCount(Guid UniqueBillID, Guid CustomerID)
        {
            int Count = 0;
            string Message = string.Empty;
            DataTable Dt = new DataTable();
            try
            {
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("UniqueBillID", UniqueBillID);
                    Parameter.Add("CustomerID", CustomerID);
                    var Reader = con.ExecuteReader("checkCountHairCutItemBillMaster", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    Dt.Load(Reader);
                }
                Count = Dt.Rows.Count;
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Count = 0;
                Message = "Error";
            }
            return (Message, Count);
        }
        public Tuple<string> SendOTPCustomer()
        {
            string Message = string.Empty;
            try
            {
                int Count = 0;
                DataTable DtCustomerRegistration = new DataTable();
                

                string accountSid = _configuration.GetValue<string>("TwiloaccountSid") ?? string.Empty;
                string authToken = _configuration.GetValue<string>("TwiloauthToken") ?? string.Empty;

                int UserOTP = GenerateSecureRandomNumber();
                TwilioClient.Init(accountSid, authToken);
                Guid UniqueBillID = Guid.Empty;

                var varCustomerID = _httpContextAccessor?.HttpContext?.Session?.GetString("CustomerID");
                Guid CustomerID = Guid.Parse(varCustomerID!);
                //if (HttpContext.Current.Session["UniqueBillID"] != null)
                if (!string.IsNullOrEmpty(_httpContextAccessor?.HttpContext?.Session?.GetString("UniqueBillID")))
                {
                    var varUniqueBillID = _httpContextAccessor?.HttpContext?.Session?.GetString("UniqueBillID");
                    UniqueBillID = Guid.Parse(varUniqueBillID!);
                }
                else
                {
                    DataTable DTCustomerMasterPrimary = new DataTable();
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader("getClientBillMasterByCustomerID", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTCustomerMasterPrimary.Load(Reader);
                    }
                    if (Guid.TryParse(DTCustomerMasterPrimary.Rows[0]["UniqueBillID"]?.ToString(),out UniqueBillID))
                    {
                        
                    }
                    
                }
                var Result = getBillMasterUniqueBillIDCount(UniqueBillID, CustomerID);
                Message = Result.Item1;
                Count = Result.Item2;
                if (Message == "Success" && Count == 0)
                {
                    var checkoutResult = clientSideCheckoutCartItem();
                    if (checkoutResult.Item1 != "Success")
                    {
                        return Tuple.Create(checkoutResult.Item1);
                    }
                    string CustomerMobileNumber = string.Empty;
                    string CustomerAddress = string.Empty;
                    string FullTiming = string.Empty;
                    string StoreMobileNumber = string.Empty;
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("CustomerID", CustomerID);
                        Parameter.Add("UniqueBillID", UniqueBillID);
                        var Reader = con.ExecuteReader("getCustomerBookingInformation", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DtCustomerRegistration = new DataTable();
                        DtCustomerRegistration.Load(Reader);
                    }
                    string ItemName = string.Empty;

                    string amPmTime = string.Empty;
                    int Bookingcount = 0;
                    if (DtCustomerRegistration.Rows.Count > 0)
                    {
                        var mobile = DtCustomerRegistration.Rows[0]["MobileNo"]?.ToString();
                        CustomerMobileNumber = !string.IsNullOrWhiteSpace(mobile) ? "+91" + mobile.Trim() : string.Empty;
                        var varCustomerAddress = DtCustomerRegistration.Rows[0]["GeneralAddress"]?.ToString();
                        CustomerAddress = !string.IsNullOrWhiteSpace(varCustomerAddress) ? varCustomerAddress : string.Empty;

                        var varItemName = DtCustomerRegistration.Rows[0]["ItemName"]?.ToString();
                        ItemName = !string.IsNullOrWhiteSpace(varItemName) ? varItemName : string.Empty;
                        string BookingDate = string.Empty;
                        for (int i = 0; i < DtCustomerRegistration.Rows.Count; i++)
                        {
                            if (!string.IsNullOrEmpty(FullTiming))
                            {
                                DateTime time = DateTime.ParseExact(DtCustomerRegistration.Rows[i]["FullTiming"].ToString(), "HH:mm:ss", null);
                                //amPmTime = time.ToString("dd/MMM/yyyy hh:mm tt");
                                amPmTime = time.ToString("hh:mm tt") + " to " + time.AddMinutes(30).ToString("hh:mm tt");
                                FullTiming = FullTiming + ", " + amPmTime;
                            }
                            else
                            {
                                DateTime time = DateTime.ParseExact(DtCustomerRegistration.Rows[i]["FullTiming"].ToString(), "HH:mm:ss", null);
                                amPmTime = time.ToString("hh:mm tt") + " to " + time.AddMinutes(30).ToString("hh:mm tt");
                                FullTiming = amPmTime;
                            }
                        }
                        Bookingcount = DtCustomerRegistration.Rows.Count;
                        //DateTime timeDate = DateTime.ParseExact(DtCustomerRegistration.Rows[0]["BookingDate"].ToString(), "yyyy-MM-dd", null);
                        BookingDate = Convert.ToDateTime(DtCustomerRegistration.Rows[0]["BookingDate"]).ToString("dd/MMM/yyyy");
                        FullTiming = BookingDate + " " + FullTiming;
                    }
                    //CustomerMobileNumber = "+919789373230";
                    StoreMobileNumber = "+919865874416";

                    var phone = PhoneNumberResource.Fetch(pathPhoneNumber: CustomerMobileNumber);
                    if (phone != null)
                    {
                        if (phone.Valid == true)
                        {
                            Message = "Valid Phone number";
                        }
                    }
                    if (Message == "Valid Phone number")
                    {
                        try
                        {
                            //var message = MessageResource.Create(
                            //     body: "Person Count: " + Bookingcount + ", booking from : " + CustomerMobileNumber + ", Time : " + FullTiming + ", Name: " + CustomerAddress + ", Item: " + ItemName,
                            //     from: "INFART",
                            //     to: StoreMobileNumber
                            // );

                            Message = "Success";
                        }
                        catch (Exception ex)
                        {
                            LogError log = new LogError();
                            log.Error(ex);
                            Message = "Success";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Success";
            }

            return Tuple.Create(Message);
        }
        public Tuple<string> validateCustomerOTP(string UserOTP)
        {
            string Message = string.Empty;
            string SentOTP = string.Empty;
            try
            {
                DataTable DtMasterPrimary = new DataTable();
                Guid UniqueBillID = getSessionvalueUniqueBillID();
                using (con = DBConnection())
                {
                    var Parameter = new DynamicParameters();
                    Parameter.Add("UserOTP", UserOTP);
                    Parameter.Add("UniqueBillID", UniqueBillID);
                    var Reader = con.ExecuteReader("validateCustomerOTP", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                    DtMasterPrimary.Load(Reader);
                    if (DtMasterPrimary.Rows.Count > 0)
                    {
                        SentOTP = Convert.ToString(DtMasterPrimary.Rows[0]["UserOTP"]);
                    }

                    if (SentOTP == UserOTP)
                    {
                        clientSideCheckoutCartItem();
                        Message = "Success";
                    }
                    else
                    {
                        Message = "Fail";
                    }
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Tuple.Create(Message);
        }
        public Tuple<string, string> checkCustomerOTPSentOrNot()
        {
            string Message = string.Empty;
            string MobileNo = string.Empty;
            try
            {
                Guid UniqueBillID = Guid.Empty;
                Guid CustomerID = Guid.Empty;

                if (getSessionvalueUniqueBillID() != Guid.Empty && getSessionvalueCustomerID() != Guid.Empty)
                {
                    UniqueBillID = getSessionvalueUniqueBillID();
                    CustomerID = getSessionvalueCustomerID();
                    DataTable DTMasterPrimary = new DataTable();
                    using (con = DBConnection())
                    {
                        var Parameter = new DynamicParameters();
                        Parameter.Add("UniqueBillID", UniqueBillID);
                        Parameter.Add("CustomerID", CustomerID);
                        var Reader = con.ExecuteReader("checkCustomerOTPSentOrNot", Parameter, commandType: CommandType.StoredProcedure, commandTimeout: 0);
                        DTMasterPrimary.Load(Reader);
                        MobileNo = Convert.ToString(DTMasterPrimary.Rows[0]["MobileNo"]);
                        if (string.IsNullOrEmpty(DTMasterPrimary.Rows[0]["UserOTP"].ToString()))
                        {
                            SendOTPCustomer();
                            Message = "Success";
                        }
                        else
                        {
                            Message = "Already OTP Sent";
                        }
                    }
                }
                else
                {
                    Message = "Session Expired";
                }
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Tuple.Create(Message, MobileNo);
        }
        public async Task<string> sendUPIPaymentRequest()
        {
            string Message = string.Empty;
            try
            {
                string apiKey = "your_api_key";
                string apiSecret = "your_api_secret";
                string url = "https://api.razorpay.com/v1/payment_links";

                var requestBody = new
                {
                    amount = 10000, // Amount in paisa (10000 = ₹100)
                    currency = "INR",
                    accept_partial = false,
                    description = "Payment request",
                    customer = new
                    {
                        name = "John Doe",
                        email = "johndoe@example.com",
                        contact = "9789373230"
                    },
                    upi_link = true // UPI collect request
                };

                using (HttpClient client = new HttpClient())
                {
                    var byteArray = Encoding.ASCII.GetBytes($"{apiKey}:{apiSecret}");
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(byteArray));

                    var content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");
                    HttpResponseMessage response = await client.PostAsync(url, content);

                    string result = await response.Content.ReadAsStringAsync();

                }
                Message = "Success";
            }
            catch (Exception ex)
            {
                LogError log = new LogError();
                log.Error(ex);
                Message = "Error";
            }
            return Message;
        }
    }
}
