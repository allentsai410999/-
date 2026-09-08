using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Linq;
using System.Web.Http;
using Dapper;

namespace HiyasuAPI.Controllers
{
    /// <summary>
    /// 會報詳情 —「單據處理狀況」
    ///
    /// 規則：CHI 單據上出現該員姓名即算「處理單據 +1」，並標示處理項目。
    ///
    /// 【只統計有實際處理時間的動作】
    /// 資料來源是 CMSComp**.dbo.ShippingStatusLog（有 OccurredAt，精準到秒），
    /// 不使用單據日期（BillDate/MoveDate/AdjustDate）回推，因為單據日期是開單日、
    /// 不是處理日，跨日處理會歸錯人也歸錯天。
    ///
    /// 涵蓋的動作（Remark 內含操作人姓名，格式固定為「由&lt;姓名&gt;…」）：
    ///   StatusCode=2  完成訂單覆核 → 覆核        （HistoryOrderController）
    ///   StatusCode=13 完成訂單挑貨 → 挑貨/點收   （Shipment_PickingController / Purchas_ReceivingController）
    ///   StatusCode=20 完成出庫驗收 → 驗貨        （OutboundCheckController）
    ///   StatusCode=25 完成入庫清點 → 清點        （Purchas_InspectionController）
    ///
    /// 未涵蓋（見 Excluded 欄位，會一併回給前端說明）：
    ///   - 訂單提交（StatusCode=1）：log 的 Remark 寫的是訂單備註，沒有操作人姓名。
    ///   - 調撥、調整（報廢/盤點/組合）、借還、財務人事類：完全沒有寫處理紀錄 log。
    /// </summary>
    [RoutePrefix("api/WorkReport_BillHandle")]
    public class WorkReport_BillHandleController : ApiController
    {
        private const string BuildTag = "WorkReport_BillHandleController-20260908";

        // 有紀錄操作人的 StatusCode
        private const int SC_APPROVE = 2;   // 完成訂單覆核
        private const int SC_PICK = 13;     // 完成訂單挑貨（Flag=2 出庫挑貨 / Flag=4 到貨點收共用）
        private const int SC_OUTCHECK = 20; // 完成出庫驗收
        private const int SC_INCHECK = 25;  // 完成入庫清點

        #region Connection Helpers

        private string GetCMSGlobalConnStr()
        {
            var cs = ConfigurationManager.ConnectionStrings["CMSGlobal"];
            if (cs == null || string.IsNullOrWhiteSpace(cs.ConnectionString))
                return "";
            return cs.ConnectionString;
        }

        private string GetCMSCompConnStr(string comp)
        {
            comp = NormalizeComp(comp);
            var cs = ConfigurationManager.ConnectionStrings["CMSComp" + comp];
            if (cs != null && !string.IsNullOrWhiteSpace(cs.ConnectionString))
                return cs.ConnectionString;
            return "";
        }

        private string GetCHICompConnStr(string comp)
        {
            comp = NormalizeComp(comp);
            var cs = ConfigurationManager.ConnectionStrings["CHIComp" + comp];
            if (cs != null && !string.IsNullOrWhiteSpace(cs.ConnectionString))
                return cs.ConnectionString;
            var fallback = ConfigurationManager.ConnectionStrings["CHIComp01"];
            return fallback == null ? "" : fallback.ConnectionString;
        }

        private static string NormalizeComp(string comp)
        {
            comp = (comp ?? "").Trim();
            if (comp.Length == 1) comp = "0" + comp;
            if (comp.Length == 0) comp = "01";
            if (comp.Length > 2) comp = comp.Substring(comp.Length - 2);
            return comp;
        }

        private static bool ColumnExists(SqlConnection conn, string schema, string table, string column)
        {
            const string sql = @"
SELECT COUNT(1)
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA=@Schema
  AND TABLE_NAME=@Table
  AND COLUMN_NAME=@Column;";
            try
            {
                return conn.ExecuteScalar<int>(sql, new { Schema = schema, Table = table, Column = column }) > 0;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region DTO

        public class ActionCountDto
        {
            public string Code { get; set; }
            public string Name { get; set; }
            public int Count { get; set; }
        }

        public class BillHandleDto
        {
            public string BillNo { get; set; }
            public string BillType { get; set; }
            public string ActionCode { get; set; }
            public string ActionName { get; set; }
            public string OccurredAt { get; set; }
        }

        private class LogRow
        {
            public string BillNo { get; set; }
            public int StatusCode { get; set; }
            public string StatusName { get; set; }
            public DateTime OccurredAt { get; set; }
            public string Remark { get; set; }
        }

        private class DailyResult
        {
            public bool Ok { get; set; }
            public string Msg { get; set; }
            public string Comp { get; set; }
            public string Date { get; set; }
            public string LoginId { get; set; }
            public string UserName { get; set; }
            public int Total { get; set; }
            public List<ActionCountDto> Actions { get; set; }
            public List<BillHandleDto> Bills { get; set; }

            public DailyResult()
            {
                Msg = "";
                Comp = "";
                Date = "";
                LoginId = "";
                UserName = "";
                Actions = new List<ActionCountDto>();
                Bills = new List<BillHandleDto>();
            }

            public DailyResult Fail(string msg)
            {
                Ok = false;
                Msg = msg;
                return this;
            }
        }

        /// <summary>統計未涵蓋的範圍，一併回給前端，避免看報表的人誤以為這是全部工作量。</summary>
        private static readonly string[] Excluded =
        {
            "訂單提交：ShippingStatusLog 的備註寫的是訂單備註，沒有操作人姓名，無法歸屬。",
            "調撥、調整（報廢/盤點/組合）、借還、財務人事類：沒有寫處理紀錄，無實際處理時間可歸屬。"
        };

        #endregion

        #region Helpers

        /// <summary>依登入帳號取姓名（與其他 Controller 一致，容忍 UserID 內的 '*'）。</summary>
        private string GetUserName(string loginId)
        {
            var connStr = GetCMSGlobalConnStr();
            if (string.IsNullOrWhiteSpace(connStr)) return "";

            try
            {
                using (var g = new SqlConnection(connStr))
                {
                    g.Open();
                    return g.QueryFirstOrDefault<string>(@"
SELECT TOP 1 ISNULL(UserName,'')
FROM dbo.EbpPerson WITH(NOLOCK)
WHERE REPLACE(ISNULL(UserID,''),'*','') = @id;", new { id = loginId }) ?? "";
                }
            }
            catch
            {
                return "";
            }
        }

        /// <summary>接受 yyyyMMdd 或 yyyy-MM-dd，回傳當日 00:00。</summary>
        private static bool TryParseDate(string date, out DateTime day)
        {
            day = DateTime.Today;
            date = (date ?? "").Trim();
            if (date.Length == 0) return true;

            if (DateTime.TryParseExact(date, "yyyyMMdd", null,
                    System.Globalization.DateTimeStyles.None, out day))
                return true;

            if (DateTime.TryParseExact(date, "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out day))
                return true;

            return false;
        }

        /// <summary>
        /// 各 StatusCode 對應的 Remark 全文（寫入端固定組法：「由」+姓名+動作）。
        /// 用完全相等比對，不用 LIKE —— LIKE '%姓名%' 會讓「王小明」比中「王小明華」。
        /// </summary>
        private static Dictionary<string, int> BuildRemarkMap(string userName)
        {
            var nm = (userName ?? "").Trim();
            return new Dictionary<string, int>(StringComparer.Ordinal)
            {
                { "由" + nm + "覆核",         SC_APPROVE },
                { "由" + nm + "完成挑貨",     SC_PICK },
                { "由" + nm + "完成出庫驗收", SC_OUTCHECK },
                { "由" + nm + "完成入庫清點", SC_INCHECK },
            };
        }

        private static string ActionCodeOf(int statusCode, int? flag)
        {
            switch (statusCode)
            {
                case SC_APPROVE: return "CHECK";
                case SC_PICK: return flag == 4 ? "RECEIVE" : "PICK";
                case SC_OUTCHECK: return "INSPECT";
                case SC_INCHECK: return "COUNT";
                default: return "OTHER";
            }
        }

        private static string ActionNameOf(string actionCode)
        {
            switch (actionCode)
            {
                case "CHECK": return "覆核";
                case "PICK": return "挑貨";
                case "RECEIVE": return "點收";
                case "INSPECT": return "驗貨";
                case "COUNT": return "清點";
                default: return "其他";
            }
        }

        private static string BillTypeOf(int? flag)
        {
            if (flag == 2) return "銷貨訂單";
            if (flag == 4) return "採購訂單";
            return "";
        }

        /// <summary>查 CHI 取單別（Flag），用來區分 StatusCode=13 是出庫挑貨還是到貨點收。</summary>
        private Dictionary<string, int> GetBillFlags(string comp, List<string> billNos)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (billNos == null || billNos.Count == 0) return map;

            var connStr = GetCHICompConnStr(comp);
            if (string.IsNullOrWhiteSpace(connStr)) return map;

            try
            {
                using (var chi = new SqlConnection(connStr))
                {
                    chi.Open();
                    var rows = chi.Query(@"
SELECT LTRIM(RTRIM(BillNO)) AS BillNO, ISNULL(Flag,0) AS Flag
FROM dbo.ordBillMain WITH(NOLOCK)
WHERE BillNO IN @nos;", new { nos = billNos }, commandTimeout: 30);

                    foreach (var r in rows)
                    {
                        string no = (r.BillNO ?? "").ToString().Trim();
                        if (no.Length == 0 || map.ContainsKey(no)) continue;
                        map[no] = Convert.ToInt32(r.Flag ?? 0);
                    }
                }
            }
            catch
            {
                // 取不到單別時，StatusCode=13 一律當作「挑貨」，不讓整支 API 掛掉
            }

            return map;
        }

        #endregion

        // =========================================================
        // GET api/WorkReport_BillHandle/GetDaily?comp=01&loginId=xxx&date=20260908
        // 單一人員、單一日期的單據處理狀況
        // =========================================================
        [HttpGet]
        [Route("GetDaily")]
        public IHttpActionResult GetDaily(string comp = "01", string loginId = "", string date = "", string userName = "")
        {
            var r = BuildDaily(comp, loginId, date, userName);
            if (!r.Ok)
                return Ok(new { ok = false, build = BuildTag, msg = r.Msg });

            return Ok(new
            {
                ok = true,
                build = BuildTag,
                comp = r.Comp,
                date = r.Date,
                loginId = r.LoginId,
                userName = r.UserName,
                total = r.Total,
                actions = r.Actions,
                bills = r.Bills,
                // 前端可直接顯示，讓看報表的人知道這個數字涵蓋到哪
                excluded = Excluded
            });
        }

        // =========================================================
        // GET api/WorkReport_BillHandle/GetDailyText?comp=01&loginId=xxx&date=20260908
        // 會報詳情「單據處理狀況」區塊的現成顯示文字
        // =========================================================
        [HttpGet]
        [Route("GetDailyText")]
        public IHttpActionResult GetDailyText(string comp = "01", string loginId = "", string date = "", string userName = "")
        {
            var r = BuildDaily(comp, loginId, date, userName);
            if (!r.Ok)
                return Ok(new { ok = false, build = BuildTag, msg = r.Msg });

            string text;
            if (r.Total == 0)
            {
                text = "當日沒有處理到的單據";
            }
            else
            {
                var parts = r.Actions.Select(a => a.Name + " " + a.Count + " 筆").ToList();
                text = "處理單據 " + r.Total + " 筆（" + string.Join("、", parts) + "）";
            }

            return Ok(new
            {
                ok = true,
                build = BuildTag,
                comp = r.Comp,
                date = r.Date,
                userName = r.UserName,
                total = r.Total,
                text,
                actions = r.Actions,
                bills = r.Bills,
                excluded = Excluded
            });
        }

        // =========================================================
        // 共用計算
        // =========================================================
        private DailyResult BuildDaily(string comp, string loginId, string date, string userName)
        {
            var result = new DailyResult();

            try
            {
                comp = NormalizeComp(comp);
                result.Comp = comp;

                DateTime day;
                if (!TryParseDate(date, out day))
                    return result.Fail("date 格式需為 yyyyMMdd 或 yyyy-MM-dd");

                result.Date = day.ToString("yyyyMMdd");

                loginId = (loginId ?? "").Replace("*", "").Trim();
                userName = (userName ?? "").Trim();
                result.LoginId = loginId;

                if (userName.Length == 0)
                {
                    if (loginId.Length == 0)
                        return result.Fail("loginId is required");
                    userName = GetUserName(loginId);
                }

                if (userName.Length == 0)
                    return result.Fail("找不到人員姓名（EbpPerson.UserName）");

                result.UserName = userName;

                var cmsConnStr = GetCMSCompConnStr(comp);
                if (string.IsNullOrWhiteSpace(cmsConnStr))
                    return result.Fail("Connection not found: CMSComp" + comp);

                var remarkMap = BuildRemarkMap(userName);
                List<LogRow> logs;

                using (var cms = new SqlConnection(cmsConnStr))
                {
                    cms.Open();

                    // 欄位名在不同公司庫有 BillNo / BillNO 兩種寫法
                    bool hasBillNo = ColumnExists(cms, "dbo", "ShippingStatusLog", "BillNo");
                    bool hasBillNO = !hasBillNo && ColumnExists(cms, "dbo", "ShippingStatusLog", "BillNO");
                    if (!hasBillNo && !hasBillNO)
                        return result.Fail("ShippingStatusLog 沒有 BillNo 欄位");

                    if (!ColumnExists(cms, "dbo", "ShippingStatusLog", "OccurredAt") ||
                        !ColumnExists(cms, "dbo", "ShippingStatusLog", "Remark"))
                        return result.Fail("ShippingStatusLog 缺少 OccurredAt 或 Remark 欄位");

                    bool hasStatusName = ColumnExists(cms, "dbo", "ShippingStatusLog", "StatusName");

                    string billNoCol = hasBillNo ? "BillNo" : "BillNO";
                    string statusNameSel = hasStatusName
                        ? "ISNULL(StatusName,'') AS StatusName"
                        : "CAST('' AS NVARCHAR(200)) AS StatusName";

                    string sql = @"
SELECT
    LTRIM(RTRIM(ISNULL(" + billNoCol + @",''))) AS BillNo,
    ISNULL(StatusCode,0) AS StatusCode,
    " + statusNameSel + @",
    OccurredAt,
    LTRIM(RTRIM(ISNULL(Remark,''))) AS Remark
FROM dbo.ShippingStatusLog WITH(NOLOCK)
WHERE OccurredAt >= @from
  AND OccurredAt < @to
  AND StatusCode IN @codes
  AND LTRIM(RTRIM(ISNULL(Remark,''))) IN @remarks
ORDER BY OccurredAt;";

                    logs = cms.Query<LogRow>(sql, new
                    {
                        from = day.Date,
                        to = day.Date.AddDays(1),
                        codes = new[] { SC_APPROVE, SC_PICK, SC_OUTCHECK, SC_INCHECK },
                        remarks = remarkMap.Keys.ToList()
                    }, commandTimeout: 30).ToList();
                }

                // StatusCode=13 需要單別才能分辨「挑貨」與「點收」
                var pickBillNos = logs
                    .Where(x => x.StatusCode == SC_PICK)
                    .Select(x => (x.BillNo ?? "").Trim())
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var flagMap = GetBillFlags(comp, pickBillNos);

                // 同一張單、同一處理項目只算 1 筆（挑 8 個品項仍是 1 筆）；
                // 同一張單、不同處理項目算 2 筆。
                var bills = new List<BillHandleDto>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var lg in logs)
                {
                    string billNo = (lg.BillNo ?? "").Trim();
                    if (billNo.Length == 0) continue;

                    int flagVal;
                    int? flag = flagMap.TryGetValue(billNo, out flagVal) ? (int?)flagVal : null;

                    string actionCode = ActionCodeOf(lg.StatusCode, flag);
                    string key = billNo + "|" + actionCode;
                    if (!seen.Add(key)) continue;

                    bills.Add(new BillHandleDto
                    {
                        BillNo = billNo,
                        BillType = BillTypeOf(flag),
                        ActionCode = actionCode,
                        ActionName = ActionNameOf(actionCode),
                        OccurredAt = lg.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss")
                    });
                }

                result.Bills = bills
                    .OrderBy(x => x.OccurredAt, StringComparer.Ordinal)
                    .ThenBy(x => x.BillNo, StringComparer.Ordinal)
                    .ToList();

                result.Actions = bills
                    .GroupBy(x => x.ActionCode)
                    .Select(g => new ActionCountDto
                    {
                        Code = g.Key,
                        Name = ActionNameOf(g.Key),
                        Count = g.Count()
                    })
                    .OrderByDescending(x => x.Count)
                    .ThenBy(x => x.Code, StringComparer.Ordinal)
                    .ToList();

                result.Total = bills.Count;
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                return result.Fail("BuildDaily Error: " + ex.Message);
            }
        }
    }
}
