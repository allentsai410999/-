using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Linq;
using System.Web.Http;
using Dapper;
using HiyasuAPI.Helpers;

namespace HiyasuAPI.Controllers
{
    /// <summary>
    /// 會報詳情 —「單據處理狀況」
    ///
    /// 規則：CHI 單據上出現該員姓名即算「處理單據 +1」，並標示處理項目。
    /// 只統計「有實際處理時間」的動作，不用單據日期回推
    /// （單據日期是開單日不是處理日，跨日處理會歸錯天）。
    ///
    /// 資料來源，依序：
    /// 1. CMSComp**.dbo.BillHandleLog（主要）
    ///    各模組完成動作時由 Helpers/BillHandleLog 寫入，涵蓋制單、提交、覆核、
    ///    挑貨、點收、驗貨、清點、盤點、組合、借出、還回。
    /// 2. CMSComp**.dbo.ShippingStatusLog（BillHandleLog 上線前的日期才會用）
    ///    只有 4 種 StatusCode 的 Remark 有寫操作人姓名，涵蓋範圍較小。
    /// </summary>
    [RoutePrefix("api/WorkReport_BillHandle")]
    public class WorkReport_BillHandleController : ApiController
    {
        private const string BuildTag = "WorkReport_BillHandleController-20260908";

        // ShippingStatusLog 中有紀錄操作人的 StatusCode（舊資料才會用到）
        private const int SC_APPROVE = 2;   // 完成訂單覆核
        private const int SC_PICK = 13;     // 完成訂單挑貨（Flag=2 出庫挑貨 / Flag=4 到貨點收共用）
        private const int SC_OUTCHECK = 20; // 完成出庫驗收
        private const int SC_INCHECK = 25;  // 完成入庫清點

        #region Connection Helpers

        private string GetCMSGlobalConnStr()
        {
            var cs = ConfigurationManager.ConnectionStrings["CMSGlobal"];
            return cs == null ? "" : cs.ConnectionString;
        }

        private string GetCMSCompConnStr(string comp)
        {
            var cs = ConfigurationManager.ConnectionStrings["CMSComp" + NormalizeComp(comp)];
            return cs == null ? "" : cs.ConnectionString;
        }

        private string GetCHICompConnStr(string comp)
        {
            var cs = ConfigurationManager.ConnectionStrings["CHIComp" + NormalizeComp(comp)];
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
WHERE TABLE_SCHEMA=@Schema AND TABLE_NAME=@Table AND COLUMN_NAME=@Column;";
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
            public string BillTypeName { get; set; }
            public string ActionCode { get; set; }
            public string ActionName { get; set; }
            public string OccurredAt { get; set; }
        }

        private class LogRow
        {
            public string BillType { get; set; }
            public string BillNo { get; set; }
            public string ActionCode { get; set; }
            public DateTime OccurredAt { get; set; }
        }

        private class LegacyLogRow
        {
            public string BillNo { get; set; }
            public int StatusCode { get; set; }
            public DateTime OccurredAt { get; set; }
        }

        private class DailyResult
        {
            public bool Ok { get; set; }
            public string Msg { get; set; }
            public string Comp { get; set; }
            public string Date { get; set; }
            public string LoginId { get; set; }
            public string UserName { get; set; }
            public string Source { get; set; }
            public int Total { get; set; }
            public List<ActionCountDto> Actions { get; set; }
            public List<BillHandleDto> Bills { get; set; }
            public List<string> Excluded { get; set; }

            public DailyResult()
            {
                Msg = "";
                Comp = "";
                Date = "";
                LoginId = "";
                UserName = "";
                Source = "";
                Actions = new List<ActionCountDto>();
                Bills = new List<BillHandleDto>();
                Excluded = new List<string>();
            }

            public DailyResult Fail(string msg)
            {
                Ok = false;
                Msg = msg;
                return this;
            }
        }

        private static readonly string[] LegacyExcluded =
        {
            "這一天早於 BillHandleLog 上線日，只能用舊的 ShippingStatusLog 統計。",
            "訂單提交：舊 log 的備註寫的是訂單備註，沒有操作人姓名，無法歸屬。",
            "調撥、調整（報廢/盤點/組合）、借還：舊 log 沒有寫處理紀錄，無實際處理時間可歸屬。"
        };

        #endregion

        #region Helpers

        /// <summary>
        /// 依登入帳號取姓名與 PersonID。
        /// PersonID 也要取，因為財務／審批類單據寫進 log 的是 EbpPerson.PersonID 而不是 UserID。
        /// </summary>
        private void GetPerson(string loginId, out string userName, out string personId)
        {
            userName = "";
            personId = "";

            var connStr = GetCMSGlobalConnStr();
            if (string.IsNullOrWhiteSpace(connStr)) return;

            try
            {
                using (var g = new SqlConnection(connStr))
                {
                    g.Open();
                    var row = g.QueryFirstOrDefault(@"
SELECT TOP 1 ISNULL(UserName,'') AS UserName, ISNULL(PersonID,'') AS PersonID
FROM dbo.EbpPerson WITH(NOLOCK)
WHERE REPLACE(ISNULL(UserID,''),'*','') = @id;", new { id = loginId });

                    if (row == null) return;
                    userName = ((string)row.UserName ?? "").Trim();
                    personId = ((string)row.PersonID ?? "").Trim();
                }
            }
            catch
            {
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

            return DateTime.TryParseExact(date, "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out day);
        }

        /// <summary>
        /// 舊 ShippingStatusLog 的 Remark 全文（寫入端固定組法：「由」+姓名+動作）。
        /// 用完全相等比對，不用 LIKE —— LIKE '%姓名%' 會讓「王小明」比中「王小明華」。
        /// </summary>
        private static List<string> BuildLegacyRemarks(string userName)
        {
            var nm = (userName ?? "").Trim();
            return new List<string>
            {
                "由" + nm + "覆核",
                "由" + nm + "完成挑貨",
                "由" + nm + "完成出庫驗收",
                "由" + nm + "完成入庫清點"
            };
        }

        private static string LegacyActionCode(int statusCode, int? flag)
        {
            switch (statusCode)
            {
                case SC_APPROVE: return BillHandleLog.ActCheck;
                case SC_PICK: return flag == 4 ? BillHandleLog.ActReceive : BillHandleLog.ActPick;
                case SC_OUTCHECK: return BillHandleLog.ActInspect;
                case SC_INCHECK: return BillHandleLog.ActCount;
                default: return "";
            }
        }

        /// <summary>查 CHI 取單別（Flag），用來區分舊 log 的 StatusCode=13 是出庫挑貨還是到貨點收。</summary>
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
                source = r.Source,
                total = r.Total,
                actions = r.Actions,
                bills = r.Bills,
                excluded = r.Excluded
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
                source = r.Source,
                total = r.Total,
                text,
                actions = r.Actions,
                bills = r.Bills,
                excluded = r.Excluded
            });
        }

        // =========================================================
        // GET api/WorkReport_BillHandle/GetBillHistory?comp=01&billType=ORD&billNo=xxx
        // 一張單的處理歷程（誰在什麼時間做了什麼）
        // =========================================================
        [HttpGet]
        [Route("GetBillHistory")]
        public IHttpActionResult GetBillHistory(string comp = "01", string billType = "", string billNo = "")
        {
            try
            {
                comp = NormalizeComp(comp);
                billNo = (billNo ?? "").Trim();
                if (billNo.Length == 0)
                    return Ok(new { ok = false, build = BuildTag, msg = "billNo is required" });

                var connStr = GetCMSCompConnStr(comp);
                if (string.IsNullOrWhiteSpace(connStr))
                    return Ok(new { ok = false, build = BuildTag, msg = "Connection not found: CMSComp" + comp });

                using (var cms = new SqlConnection(connStr))
                {
                    cms.Open();
                    if (!BillHandleLog.TableExists(cms, comp))
                        return Ok(new { ok = false, build = BuildTag, msg = "BillHandleLog 尚未建立，請先執行 SQL/CreateBillHandleLogTable.sql" });

                    billType = (billType ?? "").Trim();

                    var rows = cms.Query(@"
SELECT BillType, BillNo, ActionCode, ISNULL(ActionName,'') AS ActionName,
       ISNULL(PersonID,'') AS PersonID, ISNULL(UserName,'') AS UserName,
       OccurredAt, RowNo, Qty, ISNULL(Remark,'') AS Remark, ISNULL(Source,'') AS Source
FROM dbo.BillHandleLog WITH(NOLOCK)
WHERE BillNo = @billNo
  AND (@billType = '' OR BillType = @billType)
ORDER BY OccurredAt;", new { billNo, billType }, commandTimeout: 30).ToList();

                    return Ok(new { ok = true, build = BuildTag, comp, billNo, count = rows.Count, data = rows });
                }
            }
            catch (Exception ex)
            {
                return Ok(new { ok = false, build = BuildTag, msg = "GetBillHistory Error: " + ex.Message });
            }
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

                string personId = "";
                if (loginId.Length > 0)
                {
                    string nameFromDb;
                    GetPerson(loginId, out nameFromDb, out personId);
                    if (userName.Length == 0) userName = nameFromDb;
                }

                if (userName.Length == 0 && loginId.Length == 0)
                    return result.Fail("loginId is required");

                result.UserName = userName;

                var cmsConnStr = GetCMSCompConnStr(comp);
                if (string.IsNullOrWhiteSpace(cmsConnStr))
                    return result.Fail("Connection not found: CMSComp" + comp);

                using (var cms = new SqlConnection(cmsConnStr))
                {
                    cms.Open();

                    // BillHandleLog 存在，而且這一天不早於它的第一筆資料 → 走新來源
                    if (BillHandleLog.TableExists(cms, comp))
                    {
                        var firstAt = cms.ExecuteScalar<DateTime?>(
                            "SELECT MIN(OccurredAt) FROM dbo.BillHandleLog WITH(NOLOCK);", commandTimeout: 30);

                        if (firstAt.HasValue && day.Date >= firstAt.Value.Date)
                        {
                            LoadFromBillHandleLog(cms, result, day, loginId, personId, userName);
                            return result;
                        }
                    }

                    LoadFromShippingStatusLog(cms, result, comp, day, userName);
                    return result;
                }
            }
            catch (Exception ex)
            {
                return result.Fail("BuildDaily Error: " + ex.Message);
            }
        }

        /// <summary>主要來源：BillHandleLog。</summary>
        private void LoadFromBillHandleLog(SqlConnection cms, DailyResult result, DateTime day, string loginId, string personId, string userName)
        {
            result.Source = "BillHandleLog";

            // 姓名、登入帳號、PersonID 任一相符即算。
            // 倉儲類寫入的是 UserID，財務／審批類寫入的是 PersonID，兩種都要比。
            var rows = cms.Query<LogRow>(@"
SELECT ISNULL(BillType,'') AS BillType,
       LTRIM(RTRIM(ISNULL(BillNo,''))) AS BillNo,
       ISNULL(ActionCode,'') AS ActionCode,
       OccurredAt
FROM dbo.BillHandleLog WITH(NOLOCK)
WHERE OccurredAt >= @from
  AND OccurredAt < @to
  AND (
        (@userName <> '' AND LTRIM(RTRIM(ISNULL(UserName,''))) = @userName)
     OR (@loginId  <> '' AND LTRIM(RTRIM(ISNULL(PersonID,''))) = @loginId)
     OR (@personId <> '' AND LTRIM(RTRIM(ISNULL(PersonID,''))) = @personId)
      )
ORDER BY OccurredAt;",
                new { from = day.Date, to = day.Date.AddDays(1), userName, loginId, personId },
                commandTimeout: 30).ToList();

            Fill(result, rows.Select(x => new BillHandleDto
            {
                BillNo = (x.BillNo ?? "").Trim(),
                BillType = (x.BillType ?? "").Trim(),
                BillTypeName = BillHandleLog.BillTypeName(x.BillType),
                ActionCode = (x.ActionCode ?? "").Trim(),
                ActionName = BillHandleLog.ActionName(x.ActionCode),
                OccurredAt = x.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss")
            }));
        }

        /// <summary>BillHandleLog 上線前的日期才用：舊的 ShippingStatusLog。</summary>
        private void LoadFromShippingStatusLog(SqlConnection cms, DailyResult result, string comp, DateTime day, string userName)
        {
            result.Source = "ShippingStatusLog";
            result.Excluded = LegacyExcluded.ToList();

            if (userName.Length == 0) return;

            bool hasBillNo = ColumnExists(cms, "dbo", "ShippingStatusLog", "BillNo");
            bool hasBillNO = !hasBillNo && ColumnExists(cms, "dbo", "ShippingStatusLog", "BillNO");
            if (!hasBillNo && !hasBillNO) return;

            if (!ColumnExists(cms, "dbo", "ShippingStatusLog", "OccurredAt") ||
                !ColumnExists(cms, "dbo", "ShippingStatusLog", "Remark"))
                return;

            string billNoCol = hasBillNo ? "BillNo" : "BillNO";

            string sql = @"
SELECT
    LTRIM(RTRIM(ISNULL(" + billNoCol + @",''))) AS BillNo,
    ISNULL(StatusCode,0) AS StatusCode,
    OccurredAt
FROM dbo.ShippingStatusLog WITH(NOLOCK)
WHERE OccurredAt >= @from
  AND OccurredAt < @to
  AND StatusCode IN @codes
  AND LTRIM(RTRIM(ISNULL(Remark,''))) IN @remarks
ORDER BY OccurredAt;";

            var logs = cms.Query<LegacyLogRow>(sql, new
            {
                from = day.Date,
                to = day.Date.AddDays(1),
                codes = new[] { SC_APPROVE, SC_PICK, SC_OUTCHECK, SC_INCHECK },
                remarks = BuildLegacyRemarks(userName)
            }, commandTimeout: 30).ToList();

            // StatusCode=13 需要單別才能分辨「挑貨」與「點收」
            var pickBillNos = logs
                .Where(x => x.StatusCode == SC_PICK)
                .Select(x => (x.BillNo ?? "").Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var flagMap = GetBillFlags(comp, pickBillNos);

            var list = new List<BillHandleDto>();
            foreach (var lg in logs)
            {
                string no = (lg.BillNo ?? "").Trim();
                if (no.Length == 0) continue;

                int flagVal;
                int? flag = flagMap.TryGetValue(no, out flagVal) ? (int?)flagVal : null;

                string actionCode = LegacyActionCode(lg.StatusCode, flag);
                if (actionCode.Length == 0) continue;

                string billType = flag == 4 ? BillHandleLog.BillPurchase : BillHandleLog.BillOrder;

                list.Add(new BillHandleDto
                {
                    BillNo = no,
                    BillType = billType,
                    BillTypeName = BillHandleLog.BillTypeName(billType),
                    ActionCode = actionCode,
                    ActionName = BillHandleLog.ActionName(actionCode),
                    OccurredAt = lg.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss")
                });
            }

            Fill(result, list);
        }

        /// <summary>
        /// 同一張單、同一處理項目只算 1 筆（挑 8 個品項仍是 1 筆）；
        /// 同一張單、不同處理項目算 2 筆。
        /// </summary>
        private static void Fill(DailyResult result, IEnumerable<BillHandleDto> rows)
        {
            var bills = new List<BillHandleDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var b in rows)
            {
                if (string.IsNullOrWhiteSpace(b.BillNo) || string.IsNullOrWhiteSpace(b.ActionCode)) continue;

                string key = b.BillType + "|" + b.BillNo + "|" + b.ActionCode;
                if (!seen.Add(key)) continue;

                bills.Add(b);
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
                    Name = BillHandleLog.ActionName(g.Key),
                    Count = g.Count()
                })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Code, StringComparer.Ordinal)
                .ToList();

            result.Total = bills.Count;
            result.Ok = true;
        }
    }
}
