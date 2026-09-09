# 會報詳情 —「單據處理狀況」

本 repo 放的是「會報詳情／單據處理狀況」這個需求的定義與實作。

## 內容

- `docs/會報詳情_單據處理狀況_定義.md`
  盤點 HiyasuAPI 所有把人員姓名／登入ID 寫進 CHI 單據的位置，定義處理項目與計數規則，
  以及本次採用的做法（在 CMS 新增 `BillHandleLog` 記錄所有處理時間戳）。

- `patches/0001-billhandlelog.patch`
  **要套用到 HiyasuAPI 的完整修改**（新增 Helper、SQL、讀取用 Controller，
  並在 49 個處理動作後面各補一行寫 log）。套用方式：

  ```bash
  cd <HiyasuAPI 專案根目錄>
  git checkout -b feature/bill-handle-log
  git apply patches/0001-billhandlelog.patch
  ```

- `HiyasuAPI/`
  patch 內新增檔案的副本，方便直接檢視：
  - `Helpers/BillHandleLog.cs`：寫入端 Helper
  - `Controllers/WorkReport_BillHandleController.cs`：會報讀取 API
  - `SQL/CreateBillHandleLogTable.sql`：建表 SQL（每間公司的 CMSComp** 各跑一次）

**每日會報是一張審批單（ApprovalFlow），不是寫死的畫面**——欄位名稱存在
`CMSGlobal.dbo.ApprovalFlow`，值存在 `CMSComp**.dbo.ApprovalFlow` 的 `NoteValue1~12`。
所以接法是後端在表單開啟時把「單據處理狀況」的值帶進去，**前端不用改**（見 patch）。

- `frontend/bill_handle_section.dart`（選用）
  前端可直接放進會報詳情頁的 Flutter 元件（含 service 與 model），
  照 `hiyasu_frontend` 現有慣例寫的（`AppConfig.apiBaseUrl`、`SessionStorageService`、Bearer token）。
  用法：

  ```dart
  BillHandleSection(
    date: reportDate,          // 會報日期 yyyyMMdd
    loginId: reporterLoginId,  // 該筆會報「回報人」的登入帳號
  )
  ```

  ⚠️ `loginId` 要傳被查詢的那個人，不是當前登入者——主管看別人的會報時傳錯會查到自己。

## 部署順序

1. 每一間公司的 CMSComp** 執行 `CreateBillHandleLogTable.sql`
2. 部署 HiyasuAPI
3. 每日會報的「單據處理狀況」會由後端自動帶入，前端不需異動。
   欄位名稱若不叫「單據處理狀況」，用 Web.config 的
   `BillHandleAutoFillFieldLabels` 指定（逗號分隔）。

表還沒建時 Helper 會自動略過，所以 1 和 2 的順序可以對調。
