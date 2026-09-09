using System;
using System.Collections.Concurrent;
using System.Configuration;
using System.Data.SqlClient;
using Dapper;

namespace HiyasuAPI.Helpers
{
    /// <summary>
    /// 單據處理紀錄（會報詳情「單據處理狀況」的資料來源）。
    ///
    /// 每一次「人對單據做了處理」就寫一筆到 CMSComp**.dbo.BillHandleLog，
    /// 記錄「誰、在什麼時間、對哪張單、做了什麼」。
    ///
    /// 為什麼需要這張表：
    /// CHI 單據上的 Maker/Permitter/UDef1/UDef2/UserDef1/UserDef2 只保留「最後狀態」，
    /// 沒有時間戳，而且被下一個人覆蓋後前一個人的工作量就永久消失，
    /// 無法用來統計「某人某天處理了幾張單」。
    ///
    /// 使用原則：
    /// - 只在動作「確實成功」之後呼叫（affected > 0 / Commit 之後）。
    /// - 這支 Helper 永遠不丟例外，寫 log 失敗不影響主要作業。
    /// - 建表 SQL 見 SQL/CreateBillHandleLogTable.sql；表不存在時自動略過。
    /// </summary>
    public static class BillHandleLog
    {
        #region 單別（BillType）

        public const string BillOrder = "ORD";      // ordBillMain Flag=2 銷貨訂單
        public const string BillPurchase = "PUR";   // ordBillMain Flag=4 採購訂單
        public const string BillStock = "STK";      // stkBillMain（銷貨退回 600 / 進貨退出 200）
        public const string BillMove = "MOVE";      // stkMoveMain 調撥單
        public const string BillAdjust = "ADJ";     // stkAdjustMain 調整單（報廢/盤點/組合）
        public const string BillBorrow = "BORROW";  // stkBorrowMain 借出單
        public const string BillReturn = "RETURN";  // stkReturnMain 還回單
        public const string BillImport = "IMP";     // impPurchaseMain 進口採購單
        public const string BillPayApply = "PAYAPPLY"; // comPayApplyMainLYJ 請款/支出申請單
        public const string BillPayment = "PAYMENT";   // comPaymentMainLYJ 付款單
        public const string BillFund = "FUND";         // comFundMain 費用/帳款單
        public const string BillBank = "BANK";         // accDepositDraw / accBankTransfer 銀行單據
        public const string BillSalary = "SALARY";     // humSalaryMain 薪資單

        #endregion

        #region 處理項目（ActionCode）

        public const string ActMake = "MAKE";           // 制單
        public const string ActSubmit = "SUBMIT";       // 提交
        public const string ActCheck = "CHECK";         // 覆核
        public const string ActPick = "PICK";           // 挑貨
        public const string ActReceive = "RECEIVE";     // 點收
        public const string ActInspect = "INSPECT";     // 驗貨
        public const string ActCount = "COUNT";         // 清點
        public const string ActStocktake = "STOCKTAKE"; // 盤點
        public const string ActAssemble = "ASSEMBLE";   // 組合
        public const string ActLoan = "LOAN";           // 借出
        public const string ActGiveBack = "GIVEBACK";   // 還回
        public const string ActSign = "SIGN";           // 簽核
        public const string ActPay = "PAY";             // 付款／放行

        public static string ActionName(string actionCode)
        {
            switch ((actionCode ?? "").Trim().ToUpperInvariant())
            {
                case ActMake: return "制單";
                case ActSubmit: return "提交";
                case ActCheck: return "覆核";
                case ActPick: return "挑貨";
                case ActReceive: return "點收";
                case ActInspect: return "驗貨";
                case ActCount: return "清點";
                case ActStocktake: return "盤點";
                case ActAssemble: return "組合";
                case ActLoan: return "借出";
                case ActGiveBack: return "還回";
                case ActSign: return "簽核";
                case ActPay: return "付款";
                default: return actionCode ?? "";
            }
        }

        public static string BillTypeName(string billType)
        {
            switch ((billType ?? "").Trim().ToUpperInvariant())
            {
                case BillOrder: return "銷貨訂單";
                case BillPurchase: return "採購訂單";
                case BillStock: return "庫存單據";
                case BillMove: return "調撥單";
                case BillAdjust: return "調整單";
                case BillBorrow: return "借出單";
                case BillReturn: return "還回單";
                case BillImport: return "進口採購單";
                case BillPayApply: return "請款單";
                case BillPayment: return "付款單";
                case BillFund: return "費用單";
                case BillBank: return "銀行單據";
                case BillSalary: return "薪資單";
                default: return billType ?? "";
            }
        }

        #endregion

        #region 連線與環境檢查

        // 表存在與否的快取（避免每次寫入都查 INFORMATION_SCHEMA）
        private static readonly ConcurrentDictionary<string, Tuple<bool, DateTime>> TableCache
            = new ConcurrentDictionary<string, Tuple<bool, DateTime>>();

        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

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

        /// <summary>表是否存在（正負結果都快取 5 分鐘，建表後最多 5 分鐘生效）。</summary>
        public static bool TableExists(SqlConnection cms, string comp)
        {
            string key = NormalizeComp(comp);

            Tuple<bool, DateTime> cached;
            if (TableCache.TryGetValue(key, out cached) && DateTime.Now - cached.Item2 < CacheTtl)
                return cached.Item1;

            bool exists = false;
            try
            {
                exists = cms.ExecuteScalar<int>(@"
SELECT COUNT(1)
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME='BillHandleLog';") > 0;
            }
            catch
            {
                exists = false;
            }

            TableCache[key] = Tuple.Create(exists, DateTime.Now);
            return exists;
        }

        private static string ResolveUserName(string loginId)
        {
            loginId = (loginId ?? "").Replace("*", "").Trim();
            if (loginId.Length == 0) return "";

            try
            {
                var connStr = GetCmsGlobalConnStr();
                if (string.IsNullOrWhiteSpace(connStr)) return "";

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

        #endregion

        /// <summary>
        /// 寫一筆處理紀錄。永遠不丟例外。
        /// </summary>
        /// <param name="comp">公司別，例如 "01"</param>
        /// <param name="billType">單別，用本類別的 Bill* 常數</param>
        /// <param name="billNo">單號</param>
        /// <param name="actionCode">處理項目，用本類別的 Act* 常數</param>
        /// <param name="loginId">登入帳號（EbpPerson.UserID）；沒有就傳 null</param>
        /// <param name="userName">姓名（EbpPerson.UserName）；留空會用 loginId 反查</param>
        /// <param name="source">來源模組代碼，例如 "B0101"</param>
        /// <param name="rowNo">明細列號（整單動作傳 null）</param>
        /// <param name="qty">明細數量（整單動作傳 null）</param>
        /// <param name="remark">備註</param>
        public static void Write(
            string comp,
            string billType,
            string billNo,
            string actionCode,
            string loginId,
            string userName,
            string source = null,
            int? rowNo = null,
            decimal? qty = null,
            string remark = null)
        {
            try
            {
                comp = NormalizeComp(comp);
                billNo = (billNo ?? "").Trim();
                if (billNo.Length == 0) return;

                actionCode = (actionCode ?? "").Trim().ToUpperInvariant();
                if (actionCode.Length == 0) return;

                loginId = (loginId ?? "").Replace("*", "").Trim();
                userName = (userName ?? "").Trim();
                if (userName.Length == 0) userName = ResolveUserName(loginId);

                // 姓名與帳號都沒有就不寫，寫了也歸不到人
                if (userName.Length == 0 && loginId.Length == 0) return;

                var connStr = GetCmsCompConnStr(comp);
                if (string.IsNullOrWhiteSpace(connStr)) return;

                using (var cms = new SqlConnection(connStr))
                {
                    cms.Open();
                    if (!TableExists(cms, comp)) return;

                    cms.Execute(@"
INSERT INTO dbo.BillHandleLog
    (BillType, BillNo, ActionCode, ActionName, PersonID, UserName, OccurredAt, RowNo, Qty, Remark, Source)
VALUES
    (@BillType, @BillNo, @ActionCode, @ActionName, @PersonID, @UserName, @OccurredAt, @RowNo, @Qty, @Remark, @Source);",
                        new
                        {
                            BillType = (billType ?? "").Trim(),
                            BillNo = billNo,
                            ActionCode = actionCode,
                            ActionName = ActionName(actionCode),
                            PersonID = loginId,
                            UserName = userName,
                            OccurredAt = DateTime.Now,
                            RowNo = rowNo,
                            Qty = qty,
                            Remark = remark,
                            Source = source
                        }, commandTimeout: 10);
                }
            }
            catch
            {
                // 寫 log 失敗不影響主要作業
            }
        }
    }
}
