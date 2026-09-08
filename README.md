# 會報詳情 —「單據處理狀況」

本 repo 放的是「會報詳情／單據處理狀況」這個需求的定義與實作。

- `docs/會報詳情_單據處理狀況_定義.md`
  盤點 HiyasuAPI 所有把人員姓名／登入ID 寫進 CHI 單據的位置，定義處理項目與計數規則。

- `HiyasuAPI/Controllers/WorkReport_BillHandleController.cs`
  單據處理狀況 API。**這個檔案要複製到 HiyasuAPI 專案的 `Controllers/` 底下**
  （HiyasuAPI 已啟用 attribute routing，放進去即可生效，不需改 WebApiConfig）。
