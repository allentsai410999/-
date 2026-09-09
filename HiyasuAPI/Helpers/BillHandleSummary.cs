using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Linq;
using Dapper;

namespace HiyasuAPI.Helpers
{
    /// <summary>
    /// 由 BillHandleLog 產生「某人某天的單據處理狀況」。
    ///
    /// 兩個地方共用同一份計算，避免規則走鐘：
    ///   1. WorkReport_BillHandleController（查詢 API）
    ///   2. ApprovalFlow_Apply_L2Controller（每日會報表單開啟時自動帶入）
    ///
    /// 計數規則：
    ///   - 同一張單、同一處理項目只算 1 筆（挑 8 個品項仍是 1 筆）
    ///   - 同一張單、不同處理項目算 2 筆（例如既挑貨又驗貨）
    /// </summary>
    public static class BillHandleSummary
    {
        public class Item
        {
            public string BillType { get; set; }
            public string BillTypeName { get; set; }
            public string BillNo { get; set; }
            public string ActionCode { get; set; }
            public string ActionName { get; set; }
            public string OccurredAt { get; set; }
        }

        public class ActionCount
        {
            public string Code { get; set; }
            public string Name { get; set; }
            public int Count { get; set; }
        }

        public class Result
        {
            public int Total { get; set; }
            public string Text { get; set; }
            public List<ActionCount> Actions { get; set; }
            public List<Item> Items { get; set; }

            public Result()
            {
                Text = EmptyText;
                Actions = new List<ActionCount>();
                Items = new List<Item>();
            }
        }

        /// <summary>沒有任何處理紀錄時的顯示文字（與會報畫面原本的用字一致）。</summary>
        public const string EmptyText = "當日沒有處理到的單據";

        private class LogRow
        {
            public string BillType { get; set; }
            public string BillNo { get; set; }
            public string ActionCode { get; set; }
            public DateTime OccurredAt { get; set; }
        }

        private static string NormalizeComp(string comp)
        {
            comp = (comp ?? "").Trim();
            if (comp.Length == 1) comp = "0" + comp;
            if (comp.Length == 0) comp = "01";
            if (comp.Length > 2) comp = comp.Substring(comp.Length - 2);
            return comp;
        }

        private static string GetCmsCompConnStr(string comp)
        {
            var cs = ConfigurationManager.ConnectionStrings["CMSComp" + NormalizeComp(comp)];
            return cs == null ? "" : cs.ConnectionString;
        }

        private static string GetCmsGlobalConnStr()
        {
            var cs = ConfigurationManager.ConnectionStrings["CMSGlobal"];
            return cs == null ? "" : cs.ConnectionString;
        }

        /// <summary>
        /// 依登入帳號取姓名與 PersonID。
        /// PersonID 也要取，因為財務／審批類單據寫進 log 的是 EbpPerson.PersonID 而不是 UserID。
        /// </summary>
        public static void GetPerson(string loginId, out string userName, out string personId)
        {
            userName = "";
            personId = "";

            loginId = (loginId ?? "").Replace("*", "").Trim();
            if (loginId.Length == 0) return;

            try
            {
                var connStr = GetCmsGlobalConnStr();
                if (string.IsNullOrWhiteSpace(connStr)) return;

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

        /// <summary>
        /// 查某人某天的處理紀錄。連線／資料表不存在時回傳空結果，不丟例外。
        /// </summary>
        public static Result GetDaily(string comp, string loginId, string personId, string userName, DateTime day)
        {
            var result = new Result();

            try
            {
                comp = NormalizeComp(comp);
                loginId = (loginId ?? "").Replace("*", "").Trim();
                personId = (personId ?? "").Trim();
                userName = (userName ?? "").Trim();

                if (loginId.Length == 0 && personId.Length == 0 && userName.Length == 0)
                    return result;

                var connStr = GetCmsCompConnStr(comp);
                if (string.IsNullOrWhiteSpace(connStr)) return result;

                List<LogRow> rows;
                using (var cms = new SqlConnection(connStr))
                {
                    cms.Open();
                    if (!BillHandleLog.TableExists(cms, comp)) return result;

                    // 姓名、登入帳號、PersonID 任一相符即算。
                    // 倉儲類寫入的是 UserID，財務／審批類寫入的是 PersonID，兩種都要比。
                    rows = cms.Query<LogRow>(@"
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
                }

                return Build(rows.Select(x => new Item
                {
                    BillType = (x.BillType ?? "").Trim(),
                    BillTypeName = BillHandleLog.BillTypeName(x.BillType),
                    BillNo = (x.BillNo ?? "").Trim(),
                    ActionCode = (x.ActionCode ?? "").Trim(),
                    ActionName = BillHandleLog.ActionName(x.ActionCode),
                    OccurredAt = x.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss")
                }));
            }
            catch
            {
                return result;
            }
        }

        /// <summary>會報欄位要帶入的文字。查不到資料時回傳「當日沒有處理到的單據」。</summary>
        public static string GetDailyText(string comp, string loginId, DateTime day)
        {
            string userName, personId;
            GetPerson(loginId, out userName, out personId);
            return GetDaily(comp, loginId, personId, userName, day).Text;
        }

        /// <summary>把明細收斂成筆數與顯示文字（供本類別與查詢 API 共用）。</summary>
        public static Result Build(IEnumerable<Item> rows)
        {
            var result = new Result();
            if (rows == null) return result;

            var bills = new List<Item>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var b in rows)
            {
                if (b == null) continue;
                if (string.IsNullOrWhiteSpace(b.BillNo) || string.IsNullOrWhiteSpace(b.ActionCode)) continue;

                string key = b.BillType + "|" + b.BillNo + "|" + b.ActionCode;
                if (!seen.Add(key)) continue;

                bills.Add(b);
            }

            result.Items = bills
                .OrderBy(x => x.OccurredAt, StringComparer.Ordinal)
                .ThenBy(x => x.BillNo, StringComparer.Ordinal)
                .ToList();

            result.Actions = bills
                .GroupBy(x => x.ActionCode)
                .Select(g => new ActionCount
                {
                    Code = g.Key,
                    Name = BillHandleLog.ActionName(g.Key),
                    Count = g.Count()
                })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Code, StringComparer.Ordinal)
                .ToList();

            result.Total = bills.Count;
            result.Text = result.Total == 0
                ? EmptyText
                : "處理單據 " + result.Total + " 筆（"
                  + string.Join("、", result.Actions.Select(a => a.Name + " " + a.Count + " 筆"))
                  + "）";

            return result;
        }
    }
}
