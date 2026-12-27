// The ready-made export templates and the column rules of the exported files (#223).
import { t } from "../core/store.js";

// The files of these screens never leave these columns out; Core refuses an export without them (a test compares the two lists).
export const REQUIRED_COLUMNS = { orders: ['code','customer','status'], reports: ['code','customer','performer','area','doneAt'] };

// Columns of the two report files. The open month has no status (every order is finished), the closed one no network zone.
export const REPORT_COLUMNS = {
  live: ["code", "customer", "performer", "area", "doneAt", "dims", "qty", "printer", "material", "version", "due", "assignee", "zone"],
  snap: ["code", "customer", "performer", "area", "doneAt", "dims", "qty", "printer", "material", "finishes", "assignee", "version", "received", "due", "note"]
};

const asc = (...keys) => keys.map((key) => ({ key, dir: "asc" }));
// Shaped like an own template; the required columns come before the ones listed here. Names are read at call time.
export const TEMPLATES = {
  orders: [
    { id: "waiting", name: () => t("Export_TplWaiting"), scope: "open", filter: "trang_thai:ready", sort: asc("due"), columns: ["printer", "material", "performer", "dims", "qty", "due"] },
    { id: "overdue", name: () => t("Export_TplOverdue"), scope: "open", filter: "trang_thai:ready,sync giao_du_kien:<@today", sort: asc("due"), columns: ["due", "performer", "printer"] },
    { id: "next7", name: () => t("Export_TplNext7"), scope: "open", filter: "giao_du_kien:@today..@today+7", sort: asc("due"), columns: ["due", "performer", "qty"] },
    { id: "done", name: () => t("Export_TplDone"), scope: "current_month", filter: "trang_thai:done", sort: asc("doneAt"), columns: ["doneAt", "performer", "area"] }
  ],
  reports: [
    { id: "payroll", name: () => t("Export_TplPayroll"), scope: null, filter: "", sort: asc("performer", "doneAt"), columns: ["dims", "qty", "printer"] },
    { id: "customers", name: () => t("Export_TplCustomers"), scope: null, filter: "", sort: asc("customer", "doneAt"), columns: ["material", "dims", "qty"] },
    { id: "printers", name: () => t("Export_TplPrinters"), scope: null, filter: "", sort: asc("printer", "material"), columns: ["printer", "material", "qty"] }
  ]
};
