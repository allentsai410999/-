/* =====================================================================
   BillHandleLog — 單據處理紀錄
   資料庫：每一間公司的 CMSComp**（例如 CMSComp01）
   用途：會報詳情「單據處理狀況」的資料來源。
         記錄「誰、在什麼時間、對哪張單、做了什麼」。

   為什麼需要這張表：
   CHI 單據上的 Maker / Permitter / UDef1 / UDef2 / UserDef1 / UserDef2
   只保留「最後狀態」，沒有時間戳，被下一個人覆蓋後前一個人的紀錄就消失，
   無法統計「某人某天處理了幾張單」。

   每一間公司的 CMSComp** 都要各跑一次。
   ===================================================================== */

IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES
               WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'BillHandleLog')
BEGIN
    CREATE TABLE dbo.BillHandleLog
    (
        ID          BIGINT IDENTITY(1,1)  NOT NULL,
        BillType    NVARCHAR(20)          NOT NULL,  -- ORD/PUR/STK/MOVE/ADJ/BORROW/RETURN/IMP
        BillNo      NVARCHAR(50)          NOT NULL,
        ActionCode  NVARCHAR(20)          NOT NULL,  -- MAKE/SUBMIT/CHECK/PICK/RECEIVE/INSPECT/COUNT/STOCKTAKE/ASSEMBLE/LOAN/GIVEBACK
        ActionName  NVARCHAR(50)          NULL,      -- 制單/提交/覆核/挑貨/點收/驗貨/清點/盤點/組合/借出/還回
        PersonID    NVARCHAR(50)          NULL,      -- EbpPerson.UserID（登入帳號）
        UserName    NVARCHAR(50)          NULL,      -- EbpPerson.UserName（姓名）
        OccurredAt  DATETIME              NOT NULL,  -- 實際處理時間
        RowNo       INT                   NULL,      -- 明細列號（整單動作為 NULL）
        Qty         DECIMAL(18,4)         NULL,      -- 明細數量（整單動作為 NULL）
        Remark      NVARCHAR(200)         NULL,
        Source      NVARCHAR(50)          NULL,      -- 來源模組代碼，例如 B0101
        CONSTRAINT PK_BillHandleLog PRIMARY KEY CLUSTERED (ID)
    );

    ALTER TABLE dbo.BillHandleLog
        ADD CONSTRAINT DF_BillHandleLog_OccurredAt DEFAULT (GETDATE()) FOR OccurredAt;

    PRINT N'✅ 已建立 dbo.BillHandleLog';
END
ELSE
BEGIN
    PRINT N'ℹ️ dbo.BillHandleLog 已存在，略過建表';
END
GO

/* 會報主要查詢：某人某天做了什麼 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = 'IX_BillHandleLog_Person_Date'
                 AND object_id = OBJECT_ID('dbo.BillHandleLog'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_BillHandleLog_Person_Date
        ON dbo.BillHandleLog (UserName, OccurredAt)
        INCLUDE (BillType, BillNo, ActionCode, ActionName, PersonID);
    PRINT N'✅ 已建立 IX_BillHandleLog_Person_Date';
END
GO

/* 用登入帳號查（比姓名可靠，沒有同名問題） */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = 'IX_BillHandleLog_PersonID_Date'
                 AND object_id = OBJECT_ID('dbo.BillHandleLog'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_BillHandleLog_PersonID_Date
        ON dbo.BillHandleLog (PersonID, OccurredAt)
        INCLUDE (BillType, BillNo, ActionCode, ActionName, UserName);
    PRINT N'✅ 已建立 IX_BillHandleLog_PersonID_Date';
END
GO

/* 反查一張單的處理歷程 */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = 'IX_BillHandleLog_Bill'
                 AND object_id = OBJECT_ID('dbo.BillHandleLog'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_BillHandleLog_Bill
        ON dbo.BillHandleLog (BillType, BillNo, OccurredAt);
    PRINT N'✅ 已建立 IX_BillHandleLog_Bill';
END
GO

/* ---------------------------------------------------------------------
   常用查詢範例

   -- 某人某天的處理狀況
   SELECT ActionName, COUNT(DISTINCT BillType + '|' + BillNo) AS Cnt
   FROM dbo.BillHandleLog WITH(NOLOCK)
   WHERE UserName = N'王小明'
     AND OccurredAt >= '20260908' AND OccurredAt < '20260909'
   GROUP BY ActionName;

   -- 一張單的處理歷程
   SELECT OccurredAt, UserName, ActionName, RowNo, Qty, Remark
   FROM dbo.BillHandleLog WITH(NOLOCK)
   WHERE BillType = 'ORD' AND BillNo = 'XXXXXX'
   ORDER BY OccurredAt;
   --------------------------------------------------------------------- */
