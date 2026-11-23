using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace PrintWork.Core.Contracts
{
    public interface ILocalizationProvider
    {
        string Get(string key);
        string Format(string key, params object[] args);
    }

    public static class LocalizationKeys
    {
        public const string AppTitle = "App_Title";
        public const string AppSubtitle = "App_Subtitle";

        public const string LoginTitle = "Login_Title";
        public const string LoginServerUrl = "Login_ServerUrl";
        public const string LoginDeviceId = "Login_DeviceId";
        public const string LoginUsername = "Login_Username";
        public const string LoginPassword = "Login_Password";
        public const string LoginSubmit = "Login_Submit";
        public const string LoginConnectionSetup = "Login_ConnectionSetup";
        public const string LoginSoftUpdateBanner = "Login_SoftUpdateBanner";
        public const string LoginUpdateNow = "Login_UpdateNow";
        public const string LoginSettingsBtn = "Login_SettingsBtn";
        public const string LoginRequiredInputs = "Login_RequiredInputs";
        public const string LoginInvalidServerUrl = "Login_InvalidServerUrl";

        public const string StatusDraft = "Status_draft";
        public const string StatusPendingSync = "Status_pending_sync";
        public const string StatusOfflineConflict = "Status_offline_conflict";

        public const string TabOrders = "Tab_Orders";
        public const string TabReports = "Tab_Reports";
        public const string TabAdmin = "Tab_Admin";

        public const string PanelDropzoneTitle = "Panel_DropzoneTitle";
        public const string PanelFiltersTitle = "Panel_FiltersTitle";
        public const string PanelDetailTitle = "Panel_DetailTitle";
        public const string PanelToggleDropzone = "Panel_ToggleDropzone";
        public const string PanelToggleFilters = "Panel_ToggleFilters";
        public const string PanelToggleDetail = "Panel_ToggleDetail";
        public const string DropzoneDropHintTitle = "Dropzone_DropHintTitle";
        public const string DropzoneDropHintSubtitle = "Dropzone_DropHintSubtitle";
        public const string DropzoneBrowseFilter = "Dropzone_BrowseFilter";

        public const string BtnRefresh = "Btn_Refresh";
        public const string BtnCreateBatchDraft = "Btn_CreateBatchDraft";
        public const string BtnDropzoneBrowse = "Btn_DropzoneBrowse";
        public const string BtnDropzoneRemove = "Btn_DropzoneRemove";
        public const string BtnNewManualOrder = "Btn_NewManualOrder";
        public const string BtnSaveOrder = "Btn_SaveOrder";
        public const string BtnPublish = "Btn_Publish";
        public const string BtnDuplicate = "Btn_Duplicate";
        public const string BtnReplaceFile = "Btn_ReplaceFile";
        public const string BtnChangePrinter = "Btn_ChangePrinter";
        public const string BtnComplete = "Btn_Complete";
        public const string BtnCompleteOnBehalf = "Btn_CompleteOnBehalf";
        public const string BtnReopen = "Btn_Reopen";
        public const string BtnCancelOrder = "Btn_CancelOrder";
        public const string BtnSoftDelete = "Btn_SoftDelete";
        public const string BtnOpenFile = "Btn_OpenFile";
        public const string BtnLoadMore = "Btn_LoadMore";
        public const string BtnFinalizeMonth = "Btn_FinalizeMonth";
        public const string BtnExportMonthXlsx = "Btn_ExportMonthXlsx";
        public const string BtnExportFilteredXlsx = "Btn_ExportFilteredXlsx";
        public const string BtnSettings = "Btn_Settings";
        public const string BtnLogout = "Btn_Logout";
        public const string BtnClose = "Btn_Close";
        public const string BtnSave = "Btn_Save";
        public const string BtnCancel = "Btn_Cancel";
        public const string BtnConfirm = "Btn_Confirm";
        public const string BtnDownloadAndUpdate = "Btn_DownloadAndUpdate";
        public const string BtnCheckUpdate = "Btn_CheckUpdate";

        public const string FilterScopeMine = "Filter_ScopeMine";
        public const string FilterScopeAll = "Filter_ScopeAll";
        public const string FilterMonth = "Filter_Month";
        public const string FilterStatus = "Filter_Status";
        public const string FilterAllStatuses = "Filter_AllStatuses";
        public const string FilterPrinter = "Filter_Printer";
        public const string FilterAllPrinters = "Filter_AllPrinters";
        public const string FilterAssignee = "Filter_Assignee";
        public const string FilterPerformer = "Filter_Performer";
        public const string FilterSearch = "Filter_Search";
        public const string FilterClear = "Filter_Clear";

        public const string ColCode = "Col_Code";
        public const string ColCustomer = "Col_Customer";
        public const string ColAssignee = "Col_Assignee";
        public const string ColPerformer = "Col_Performer";
        public const string ColPrinter = "Col_Printer";
        public const string ColMaterial = "Col_Material";
        public const string ColDimensions = "Col_Dimensions";
        public const string ColQuantity = "Col_Quantity";
        public const string ColAreaM2 = "Col_AreaM2";
        public const string ColFileVersion = "Col_FileVersion";
        public const string ColStatus = "Col_Status";
        public const string ColDs923 = "Col_Ds923";
        public const string ColDs918 = "Col_Ds918";
        public const string ColSeenAt = "Col_SeenAt";
        public const string ColUpdatedAt = "Col_UpdatedAt";
        public const string ColFileName = "Col_FileName";
        public const string ColSizeBytes = "Col_SizeBytes";
        public const string ColModifiedAt = "Col_ModifiedAt";
        public const string ColAttachedOrder = "Col_AttachedOrder";

        public const string DetailOrderCode = "Detail_OrderCode";
        public const string DetailCustomer = "Detail_Customer";
        public const string DetailAssignee = "Detail_Assignee";
        public const string DetailPerformerUsername = "Detail_PerformerUsername";
        public const string DetailPerformerDisplay = "Detail_PerformerDisplay";
        public const string DetailReceivedDate = "Detail_ReceivedDate";
        public const string DetailPrinter = "Detail_Printer";
        public const string DetailMaterial = "Detail_Material";
        public const string DetailWidth = "Detail_Width";
        public const string DetailHeight = "Detail_Height";
        public const string DetailDimUnit = "Detail_DimUnit";
        public const string DetailQuantity = "Detail_Quantity";
        public const string DetailAreaPreview = "Detail_AreaPreview";
        public const string DetailNotes = "Detail_Notes";
        public const string DetailPostProcesses = "Detail_PostProcesses";
        public const string DetailManualPath = "Detail_ManualPath";
        public const string DetailFileVersionBadge = "Detail_FileVersionBadge";
        public const string DetailFilePublishedAt = "Detail_FilePublishedAt";
        public const string DetailNasStatus = "Detail_NasStatus";
        public const string DetailLocalSmbStatus = "Detail_LocalSmbStatus";
        public const string DetailVersionsHistory = "Detail_VersionsHistory";
        public const string DetailEventsHistory = "Detail_EventsHistory";

        public const string SmbStatusIdle = "Smb_StatusIdle";
        public const string SmbStatusChecking = "Smb_StatusChecking";
        public const string SmbStatusExists = "Smb_StatusExists";
        public const string SmbStatusMissing = "Smb_StatusMissing";
        public const string SmbStatusTimedOut = "Smb_StatusTimedOut";
        public const string SmbStatusInvalidPath = "Smb_StatusInvalidPath";
        public const string SmbStatusDropzone = "Smb_StatusDropzone";

        public const string ReportYearMonth = "Report_YearMonth";
        public const string ReportLiveTotalOrders = "Report_LiveTotalOrders";
        public const string ReportLiveTotalArea = "Report_LiveTotalArea";
        public const string ReportPostFinalizeAlert = "Report_PostFinalizeAlert";
        public const string ReportSnapshotsList = "Report_SnapshotsList";
        public const string ReportRevision = "Report_Revision";
        public const string ReportCreatedBy = "Report_CreatedBy";
        public const string ReportCreatedAt = "Report_CreatedAt";
        public const string ReportDivergenceFlag = "Report_DivergenceFlag";

        public const string AdminPrinters = "Admin_Printers";
        public const string AdminMaterials = "Admin_Materials";
        public const string AdminPostProcesses = "Admin_PostProcesses";
        public const string AdminCompatibility = "Admin_Compatibility";
        public const string AdminRetentionDays = "Admin_RetentionDays";
        public const string AdminSessions = "Admin_Sessions";
        public const string AdminSessionRole = "Admin_SessionRole";
        public const string AdminSessionExpiresAt = "Admin_SessionExpiresAt";
        public const string AdminRevokeSession = "Admin_RevokeSession";
        public const string AdminRevokeAllSessions = "Admin_RevokeAllSessions";
        public const string AdminPrinterCode = "Admin_PrinterCode";
        public const string AdminPrinterName = "Admin_PrinterName";
        public const string AdminPrinterMaxWidth = "Admin_PrinterMaxWidth";
        public const string AdminSortOrder = "Admin_SortOrder";
        public const string AdminActive = "Admin_Active";
        public const string AdminItemName = "Admin_ItemName";
        public const string AdminAddItem = "Admin_AddItem";
        public const string AdminUpdateItem = "Admin_UpdateItem";
        public const string AdminSaveMatrix = "Admin_SaveMatrix";
        public const string AdminSaveSettings = "Admin_SaveSettings";
        public const string AdminAccessDenied = "Admin_AccessDenied";

        public const string DialogReasonTitle = "Dialog_ReasonTitle";
        public const string DialogReasonCode = "Dialog_ReasonCode";
        public const string DialogReasonText = "Dialog_ReasonText";
        public const string DialogReasonRequired = "Dialog_ReasonRequired";
        public const string DialogManualOrderTitle = "Dialog_ManualOrderTitle";
        public const string DialogReplaceFileTitle = "Dialog_ReplaceFileTitle";
        public const string DialogSelectReadyFile = "Dialog_SelectReadyFile";
        public const string DialogChangePrinterTitle = "Dialog_ChangePrinterTitle";
        public const string DialogSelectPrinter = "Dialog_SelectPrinter";

        public const string SettingsTitle = "Settings_Title";
        public const string SettingsWorkshopUnc = "Settings_WorkshopUnc";
        public const string SettingsOfficeDropzoneUnc = "Settings_OfficeDropzoneUnc";
        public const string SettingsEventsTransport = "Settings_EventsTransport";
        public const string SettingsTheme = "Settings_Theme";
        public const string SettingsSoftwareRender = "Settings_SoftwareRender";
        public const string SettingsRestartNote = "Settings_RestartNote";
        public const string SettingsPinnedCertHost = "Settings_PinnedCertHost";
        public const string SettingsPinnedCertSha256 = "Settings_PinnedCertSha256";
        public const string SettingsInvalidPin = "Settings_InvalidPin";

        public const string ThemeLight = "Theme_Light";
        public const string ThemeDark = "Theme_Dark";
        public const string ThemeAuto = "Theme_Auto";

        public const string UpdateGateTitle = "Update_GateTitle";
        public const string UpdateGateMessage = "Update_GateMessage";
        public const string UpdateCurrentVersion = "Update_CurrentVersion";
        public const string UpdateLatestVersion = "Update_LatestVersion";
        public const string UpdateMinVersion = "Update_MinVersion";
        public const string UpdateReleaseNotes = "Update_ReleaseNotes";
        public const string UpdateDownloading = "Update_Downloading";
        public const string UpdateVerifying = "Update_Verifying";
        public const string UpdateLaunching = "Update_Launching";
        public const string UpdateDowngradeBlocked = "Update_DowngradeBlocked";
        public const string UpdateIntegrityFailed = "Update_IntegrityFailed";

        public const string TrayOpen = "Tray_Open";
        public const string TraySettings = "Tray_Settings";
        public const string TrayExit = "Tray_Exit";
        public const string TrayUrgentTitle = "Tray_UrgentTitle";
        public const string TraySessionRevoked = "Tray_SessionRevoked";
        public const string ConnLiveSse = "Conn_LiveSse";
        public const string ConnLiveWs = "Conn_LiveWs";
        public const string ConnFallbackPoll = "Conn_FallbackPoll";
        public const string ConnConnecting = "Conn_Connecting";
        public const string ConnOfflineWorkshop = "Conn_OfflineWorkshop";
        public const string OfflineBannerTitle = "Offline_BannerTitle";
        public const string OfflineBannerPendingSync = "Offline_BannerPendingSync";
        public const string OfflineConflictBanner = "Offline_ConflictBanner";
        public const string BtnDismissConflict = "Btn_DismissConflict";

        public const string ExcelSheetSummary = "Excel_SheetSummary";
        public const string ExcelSheetDetails = "Excel_SheetDetails";
        public const string ExcelColOperator = "Excel_ColOperator";
        public const string ExcelColCompletedOrders = "Excel_ColCompletedOrders";
        public const string ExcelColTotalAreaM2 = "Excel_ColTotalAreaM2";
        public const string ExcelColOrderCode = "Excel_ColOrderCode";
        public const string ExcelColCustomer = "Excel_ColCustomer";
        public const string ExcelColCoordinator = "Excel_ColCoordinator";
        public const string ExcelColPrinter = "Excel_ColPrinter";
        public const string ExcelColMaterial = "Excel_ColMaterial";
        public const string ExcelColWidthMm = "Excel_ColWidthMm";
        public const string ExcelColHeightMm = "Excel_ColHeightMm";
        public const string ExcelColQuantity = "Excel_ColQuantity";
        public const string ExcelColAreaM2 = "Excel_ColAreaM2";
        public const string ExcelColFileVersion = "Excel_ColFileVersion";
        public const string ExcelColReceivedDate = "Excel_ColReceivedDate";
        public const string ExcelColCompletedAt = "Excel_ColCompletedAt";
        public const string ExcelColNotes = "Excel_ColNotes";

        public const string MsgSaved = "Msg_Saved";
        public const string MsgPublished = "Msg_Published";
        public const string MsgCompleted = "Msg_Completed";
        public const string MsgExportSuccess = "Msg_ExportSuccess";
        public const string MsgInvalidNumber = "Msg_InvalidNumber";
        public const string MsgOfflineCompleteQueued = "Msg_OfflineCompleteQueued";
        public const string MsgOfflineSynced = "Msg_OfflineSynced";
        public const string MsgOfflineConflictDetected = "Msg_OfflineConflictDetected";
        public const string MsgLogoutPendingOutboxConfirm = "Msg_LogoutPendingOutboxConfirm";
        public const string MsgDropzoneStagedSummary = "Msg_DropzoneStagedSummary";
        public const string MsgDropzoneAllRejected = "Msg_DropzoneAllRejected";
        public const string MsgDropzoneRemovedSummary = "Msg_DropzoneRemovedSummary";
        public const string MsgDropzoneNoSelectableFiles = "Msg_DropzoneNoSelectableFiles";
        public const string MsgDropzoneNothingSelected = "Msg_DropzoneNothingSelected";

        public const string NetUnreachable = "Net_Unreachable";
        public const string NetDnsFailed = "Net_DnsFailed";
        public const string NetTimeout = "Net_Timeout";
        public const string NetTlsFailed = "Net_TlsFailed";
        public const string NetGeneric = "Net_Generic";

        public static string ErrorKey(string errorCode) => "Err_" + errorCode;
        public static string RoleKey(string roleCode) => "Role_" + roleCode;
        public static string NasStateKey(string nasState) => "Nas_" + nasState;
        public static string ReasonKey(string reasonCode) => "Reason_" + reasonCode;
        public static string OrderStatusKey(string status) => "Status_" + status;
        public static string EventTypeKey(string eventType) => "Event_" + eventType;
        public static string DropzoneStateKey(string state) => "Dropzone_" + state;
        public static string AlertKindKey(string alertKind) => "Alert_" + alertKind;

        public static IReadOnlyList<string> GetAllKeys()
        {
            var keys = new List<string>();
            FieldInfo[] fields = typeof(LocalizationKeys).GetFields(
                BindingFlags.Public | BindingFlags.Static);
            foreach (FieldInfo f in fields)
            {
                if (f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
                {
                    if (f.GetRawConstantValue() is string val)
                    {
                        keys.Add(val);
                    }
                }
            }

            foreach (string code in ServerCodes.ErrorCodes)
            {
                keys.Add(ErrorKey(code));
            }
            foreach (string code in ServerCodes.RoleCodes)
            {
                keys.Add(RoleKey(code));
            }
            foreach (string code in ServerCodes.NasStates)
            {
                keys.Add(NasStateKey(code));
            }
            foreach (string code in ServerCodes.ReasonCodes)
            {
                keys.Add(ReasonKey(code));
            }
            foreach (string code in ServerCodes.OrderStatuses)
            {
                keys.Add(OrderStatusKey(code));
            }
            foreach (string code in ServerCodes.EventTypes)
            {
                keys.Add(EventTypeKey(code));
            }
            foreach (string code in ServerCodes.DropzoneFileStates)
            {
                keys.Add(DropzoneStateKey(code));
            }
            foreach (string code in ServerCodes.AlertKinds)
            {
                keys.Add(AlertKindKey(code));
            }

            return keys;
        }

        public static ExportLabels BuildExportLabels(ILocalizationProvider loc)
        {
            return new ExportLabels
            {
                SheetSummary = loc.Get(ExcelSheetSummary),
                SheetDetails = loc.Get(ExcelSheetDetails),
                ColOperator = loc.Get(ExcelColOperator),
                ColCompletedOrders = loc.Get(ExcelColCompletedOrders),
                ColTotalAreaM2 = loc.Get(ExcelColTotalAreaM2),
                ColOrderCode = loc.Get(ExcelColOrderCode),
                ColCustomer = loc.Get(ExcelColCustomer),
                ColCoordinator = loc.Get(ExcelColCoordinator),
                ColPrinter = loc.Get(ExcelColPrinter),
                ColMaterial = loc.Get(ExcelColMaterial),
                ColWidthMm = loc.Get(ExcelColWidthMm),
                ColHeightMm = loc.Get(ExcelColHeightMm),
                ColQuantity = loc.Get(ExcelColQuantity),
                ColAreaM2 = loc.Get(ExcelColAreaM2),
                ColFileVersion = loc.Get(ExcelColFileVersion),
                ColReceivedDate = loc.Get(ExcelColReceivedDate),
                ColCompletedAt = loc.Get(ExcelColCompletedAt),
                ColNotes = loc.Get(ExcelColNotes),
            };
        }

        public static string FormatVietnamTime(long? epochMs)
        {
            if (!epochMs.HasValue)
            {
                return "-";
            }
            System.DateTimeOffset utc = System.DateTimeOffset.FromUnixTimeMilliseconds(epochMs.Value);
            System.DateTimeOffset vn = utc.ToOffset(System.TimeSpan.FromHours(7));
            return vn.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        }
    }
}
