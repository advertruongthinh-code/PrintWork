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
        public const string ErrorDeploymentMismatch = "Err_deployment_mismatch";
        public const string LoginInvalidServerUrl = "Login_InvalidServerUrl";
        public const string LoginRememberFailed = "Login_RememberFailed";
        public const string LoginCheckingRoutes = "Login_CheckingRoutes";
        public const string LoginRouteLatency = "Login_RouteLatency";
        public const string LoginNoTrustedRoutes = "Login_NoTrustedRoutes";
        public const string LoginNoVerifiedRoute = "Login_NoVerifiedRoute";
        public const string LoginConfiguredServerOnly = "Login_ConfiguredServerOnly";
        public const string LoginVerifyServerTitle = "Login_VerifyServerTitle";
        public const string LoginVerifyServerRequired = "Login_VerifyServerRequired";
        public const string LoginServerFoundPendingConfirm = "Login_ServerFoundPendingConfirm";
        public const string LoginServerFoundPendingPrompt = "Login_ServerFoundPendingPrompt";
        public const string LoginPublicRootRequired = "Login_PublicRootRequired";
        public const string LoginLanCertificateConfirmFormat = "Login_LanCertificateConfirmFormat";
        public const string LoginDeploymentConfirmFormat = "Login_DeploymentConfirmFormat";
        public const string RouteTransportLan = "Route_TransportLan";
        public const string RouteTransportTunnel = "Route_TransportTunnel";
        public const string RouteTransportOffline = "Route_TransportOffline";

        public static string RouteTransportKey(Services.ActiveTransportKind kind) => kind switch
        {
            Services.ActiveTransportKind.Lan => RouteTransportLan,
            Services.ActiveTransportKind.Tunnel => RouteTransportTunnel,
            _ => RouteTransportOffline,
        };
        public const string SettingsCheckingSmb = "Settings_CheckingSmb";
        public const string SettingsSmbVerified = "Settings_SmbVerified";
        public const string SettingsSmbUnverified = "Settings_SmbUnverified";
        public const string SettingsTlsChainVerified = "Settings_TlsChainVerified";
        public const string SettingsTlsPinVerified = "Settings_TlsPinVerified";
        public const string SettingsCatalogOverrideRejected = "Settings_CatalogOverrideRejected";
        public const string SettingsTransportAuto = "Settings_TransportAuto";
        public const string OfflineLegacyOutbox = "Offline_LegacyOutbox";
        public const string OfflineDeploymentRequired = "Offline_DeploymentRequired";
        public const string ConnCheckOrdersAfterGap = "Conn_CheckOrdersAfterGap";
        public const string AdminCurrentSession = "Admin_CurrentSession";
        public const string AdminRevokeCurrentConfirm = "Admin_RevokeCurrentConfirm";
        public const string AdminDiagnosticsBuild = "Admin_DiagnosticsBuild";
        public const string AdminDiagnosticsStreams = "Admin_DiagnosticsStreams";
        public const string AdminDiagnosticsDirectory = "Admin_DiagnosticsDirectory";
        public const string AdminDiagnosticsNas = "Admin_DiagnosticsNas";
        public const string AdminDiagnosticsThumbs = "Admin_DiagnosticsThumbs";
        public const string AdminDiagnosticsEnabled = "Admin_DiagnosticsEnabled";
        public const string AdminDiagnosticsUnavailable = "Admin_DiagnosticsUnavailable";
        public const string AdminDiagnosticsThumbsReady = "Admin_DiagnosticsThumbsReady";
        public const string AdminDiagnosticsThumbsNotConfigured = "Admin_DiagnosticsThumbsNotConfigured";
        public const string AdminDiagnosticsThumbsUnreachable = "Admin_DiagnosticsThumbsUnreachable";

        public const string StatusDraft = "Status_draft";
        public const string StatusPendingSync = "Status_pending_sync";
        public const string StatusOfflineQueued = "Status_offline_queued";
        public const string StatusOfflineConflict = "Status_offline_conflict";

        public const string TabOrders = "Tab_Orders";
        public const string TabCalendar = "Tab_Calendar";
        public const string CalendarByPrinterRemaining = "Calendar_ByPrinterRemaining";
        public const string KanbanSync = "Kanban_Sync";
        public const string KanbanReady = "Kanban_Ready";
        public const string KanbanAssignee = "Kanban_Assignee";
        public const string KanbanDone = "Kanban_Done";
        public const string KanbanCancelled = "Kanban_Cancelled";
        public const string KanbanAscending = "Kanban_Ascending";
        public const string KanbanDescending = "Kanban_Descending";
        public const string KanbanLastLane = "Kanban_LastLane";
        public const string KanbanInvalidDrop = "Kanban_InvalidDrop";
        public const string KanbanNoDue = "Kanban_NoDue";
        public const string KanbanConfirmMissing = "Kanban_ConfirmMissing";
        public const string KanbanConfirmMissingBatch = "Kanban_ConfirmMissingBatch";
        public const string KanbanConfirmBatch = "Kanban_ConfirmBatch";
        public const string KanbanStaleOrder = "Kanban_StaleOrder";
        public const string NavReports = "Nav_Reports";
        public const string NavArchives = "Nav_Archives";
        public const string NavSessions = "Nav_Sessions";
        public const string NavAdMapping = "Nav_AdMapping";
        public const string ShellViewLoadFailed = "Shell_ViewLoadFailed";
        public const string KanbanFileWaiting = "Kanban_FileWaiting";
        public const string KanbanFileReady = "Kanban_FileReady";
        public const string KanbanNoGroup = "Kanban_NoGroup";
        public const string KanbanByMaterial = "Kanban_ByMaterial";
        public const string KanbanByCustomer = "Kanban_ByCustomer";
        public const string KanbanByUpdated = "Kanban_ByUpdated";
        public const string KanbanOrderTip = "Kanban_OrderTip";
        public const string KanbanKeyHelp = "Kanban_KeyHelp";
        public const string KanbanPinMoved = "Kanban_PinMoved";
        public const string KanbanAskAgain = "Kanban_AskAgain";
        public const string KanbanAskAgainDone = "Kanban_AskAgainDone";
        public const string KanbanDontAsk = "Kanban_DontAsk";
        public const string KanbanCompleteConfirm = "Kanban_CompleteConfirm";
        public const string KanbanCompleteOneConfirm = "Kanban_CompleteOneConfirm";
        public const string KanbanCompleteTip = "Kanban_CompleteTip";
        public const string KanbanCompletedToast = "Kanban_CompletedToast";
        public const string KanbanDismissShort = "Kanban_DismissShort";
        public const string KanbanDismissConfirm = "Kanban_DismissConfirm";
        public const string KanbanViewQueue = "Kanban_ViewQueue";
        public const string KanbanWillSend = "Kanban_WillSend";
        public const string KanbanCancelledByOffice = "Kanban_CancelledByOffice";
        public const string KanbanNewOrder = "Kanban_NewOrder";
        public const string KanbanNewOrders = "Kanban_NewOrders";
        public const string KanbanQueueTitle = "Kanban_QueueTitle";
        public const string KanbanQueueEmpty = "Kanban_QueueEmpty";
        public const string KanbanAlertNotListed = "Kanban_AlertNotListed";
        public const string KanbanLoadFailed = "Kanban_LoadFailed";
        public const string KanbanWatcherFaulted = "Kanban_WatcherFaulted";
        public const string RepSelectedSnapBanner = "Rep_SelectedSnapBanner";
        public const string RepChartsBtn = "Rep_ChartsBtn";
        public const string RepChartsShowTip = "Rep_ChartsShowTip";
        public const string RepChartsHideTip = "Rep_ChartsHideTip";
        public const string RepSnapHideTip = "Rep_SnapHideTip";
        public const string RepSnapShowTip = "Rep_SnapShowTip";
        public const string RepSnapEmpty = "Rep_SnapEmpty";
        public const string RepPrevMonth = "Rep_PrevMonth";
        public const string RepNextMonth = "Rep_NextMonth";
        public const string RepFinalizeDone = "Rep_FinalizeDone";
        public const string RepFinalizeUnknown = "Rep_FinalizeUnknown";
        public const string RepFinalizeNotWritten = "Rep_FinalizeNotWritten";
        public const string RepFilterNotApplied = "Rep_FilterNotApplied";
        public const string AdminSessionRevokeFailed = "Admin_SessionRevokeFailed";
        public const string AdminDeleteManyConfirm = "Admin_DeleteManyConfirm";
        public const string AdminDeleteManyHard = "Admin_DeleteManyHard";
        public const string AdminAdSessionTooOld = "Admin_AdSessionTooOld";
        public const string RepExportBtn = "Rep_ExportBtn";
        public const string RepExportLiveXlsx = "Rep_ExportLiveXlsx";
        public const string RepExportLiveCsv = "Rep_ExportLiveCsv";
        public const string RepExportPickedXlsx = "Rep_ExportPickedXlsx";
        public const string RepExportPickedCsv = "Rep_ExportPickedCsv";
        public const string RepExportSnapXlsx = "Rep_ExportSnapXlsx";
        public const string RepExportCsvSaved = "Rep_ExportCsvSaved";
        public const string RepNoSnapshotReconcile = "Rep_NoSnapshotReconcile";
        public const string RepTotalAreaCol = "Rep_TotalAreaCol";
        public const string RepLoadFailed = "Rep_LoadFailed";
        public const string RepNotLoaded = "Rep_NotLoaded";
        public const string RepRevFormat = "Rep_RevFormat";
        public const string RepRevManual = "Rep_RevManual";
        public const string RepRevAuto = "Rep_RevAuto";
        public const string RepChangedOrders = "Rep_ChangedOrders";
        public const string RepChangedAfterClose = "Rep_ChangedAfterClose";
        public const string RepChartOrdersCount = "Rep_ChartOrdersCount";
        public const string AdminPrintersMaterialsTitle = "Admin_PrintersMaterialsTitle";
        public const string AdminPostProcessesShort = "Admin_PostProcessesShort";
        public const string AdminCompatibleMaterials = "Admin_CompatibleMaterials";
        public const string AdminPickCompatibleMaterials = "Admin_PickCompatibleMaterials";
        public const string AdminNoCompatibleMaterials = "Admin_NoCompatibleMaterials";
        public const string AdminDeleteOrArchive = "Admin_DeleteOrArchive";
        public const string AdminRestore = "Admin_Restore";
        public const string AdminNewPrinterCode = "Admin_NewPrinterCode";
        public const string AdminNewPrinterName = "Admin_NewPrinterName";
        public const string AdminNewPostProcess = "Admin_NewPostProcess";
        public const string AdminPrinterRequired = "Admin_PrinterRequired";
        public const string AdminPrinterWidthInvalid = "Admin_PrinterWidthInvalid";
        public const string AdminPrinterAdded = "Admin_PrinterAdded";
        public const string AdminPrinterUpdated = "Admin_PrinterUpdated";
        public const string AdminPostProcessAdded = "Admin_PostProcessAdded";
        public const string AdminPostProcessUpdated = "Admin_PostProcessUpdated";
        public const string AdminMaterialAdded = "Admin_MaterialAdded";
        public const string AdminMaterialUpdated = "Admin_MaterialUpdated";
        public const string AdminMaterialRestored = "Admin_MaterialRestored";
        public const string AdminMaterialRetired = "Admin_MaterialRetired";
        public const string AdminMatrixSaved = "Admin_MatrixSaved";
        public const string AdminBatchDone = "Admin_BatchDone";
        public const string AdminRestoredDone = "Admin_RestoredDone";
        public const string AdminRename = "Admin_Rename";
        public const string AdminEmptyPrinters = "Admin_EmptyPrinters";
        public const string AdminEmptyMaterials = "Admin_EmptyMaterials";
        public const string AdminEmptyPostProcesses = "Admin_EmptyPostProcesses";
        public const string AdminConflictServerVal = "Admin_ConflictServerVal";
        public const string AdminConflictReapply = "Admin_ConflictReapply";
        public const string AdminConflictActionChanged = "Admin_ConflictActionChanged";
        public const string AdminDeleteActionHard = "Admin_DeleteActionHard";
        public const string AdminDeleteActionArchive = "Admin_DeleteActionArchive";
        public const string AdminManagerOnly = "Admin_ManagerOnly";
        public const string AdminSessionsEmpty = "Admin_SessionsEmpty";
        public const string AdminSessionCurrentBadge = "Admin_SessionCurrentBadge";
        public const string AdminSessionDevice = "Admin_SessionDevice";
        public const string AdminSessionAccount = "Admin_SessionAccount";
        public const string AdminSessionCannotRevokeSelf = "Admin_SessionCannotRevokeSelf";
        public const string AdminSessionRevokeConfirmOne = "Admin_SessionRevokeConfirmOne";
        public const string AdminSessionRevokeConfirmMany = "Admin_SessionRevokeConfirmMany";
        public const string AdminSessionRevokeAllConfirm = "Admin_SessionRevokeAllConfirm";
        public const string AdminSessionRevokedCount = "Admin_SessionRevokedCount";
        public const string AdminSessionRevokedOne = "Admin_SessionRevokedOne";
        public const string AdminSessionsByZone = "Admin_SessionsByZone";
        public const string AdminAdMappingTitle = "Admin_AdMappingTitle";
        public const string AdminAdSidCol = "Admin_AdSidCol";
        public const string AdminAdKindCol = "Admin_AdKindCol";
        public const string AdminAdRoleCol = "Admin_AdRoleCol";
        public const string AdminAdDisplayCol = "Admin_AdDisplayCol";
        public const string AdminAdKindGroup = "Admin_AdKindGroup";
        public const string AdminAdKindUser = "Admin_AdKindUser";
        public const string AdminAdNewSidPlaceholder = "Admin_AdNewSidPlaceholder";
        public const string AdminAdNewDisplayPlaceholder = "Admin_AdNewDisplayPlaceholder";
        public const string AdminAdUnsavedHint = "Admin_AdUnsavedHint";
        public const string AdminAdDiscard = "Admin_AdDiscard";
        public const string AdminAdDiscarded = "Admin_AdDiscarded";
        public const string AdminAdSave = "Admin_AdSave";
        public const string AdminAdSavedLabelOnly = "Admin_AdSavedLabelOnly";
        public const string AdminAdNeedManager = "Admin_AdNeedManager";
        public const string AdminAdInvalidSid = "Admin_AdInvalidSid";
        public const string AdminAdDuplicateSid = "Admin_AdDuplicateSid";
        public const string AdminAdBroadSid = "Admin_AdBroadSid";
        public const string AdminAdDisplayTooLong = "Admin_AdDisplayTooLong";
        public const string AdminAdSaveConfirmZones = "Admin_AdSaveConfirmZones";
        public const string AdminAdSaveConfirmLabelOnly = "Admin_AdSaveConfirmLabelOnly";
        public const string AdminAdOfficeLanRequired = "Admin_AdOfficeLanRequired";
        public const string AdminAdConflictTitle = "Admin_AdConflictTitle";
        public const string AdminAdNetworkUnknown = "Admin_AdNetworkUnknown";
        public const string AdminAdSessionAgeWarn = "Admin_AdSessionAgeWarn";
        public const string AdminAdRemovedRows = "Admin_AdRemovedRows";
        public const string AdminAdAddedRow = "Admin_AdAddedRow";
        public const string AdminAdEmpty = "Admin_AdEmpty";
        public const string AdminCatalogPermLost = "Admin_CatalogPermLost";
        public const string ArchListTab = "Arch_ListTab";
        public const string ArchTabsAria = "Arch_TabsAria";
        public const string ArchCloseTab = "Arch_CloseTab";
        public const string ArchReadOnlyTip = "Arch_ReadOnlyTip";
        public const string ArchWaitingTitle = "Arch_WaitingTitle";
        public const string ArchWaitingBody = "Arch_WaitingBody";
        public const string ArchColFile = "Arch_ColFile";
        public const string ArchColRange = "Arch_ColRange";
        public const string ArchColCreatedAt = "Arch_ColCreatedAt";
        public const string ArchColBy = "Arch_ColBy";
        public const string ArchColSha = "Arch_ColSha";
        public const string ArchShaValid = "Arch_ShaValid";
        public const string ArchEmptyList = "Arch_EmptyList";
        public const string ArchOpenSelected = "Arch_OpenSelected";
        public const string ArchApply = "Arch_Apply";
        public const string ArchFromMonth = "Arch_FromMonth";
        public const string ArchMonthsFormat = "Arch_MonthsFormat";
        public const string ArchOverlap = "Arch_Overlap";
        public const string ArchPack = "Arch_Pack";
        public const string ArchPackConfirm = "Arch_PackConfirm";
        public const string ArchPackDone = "Arch_PackDone";
        public const string ArchPacked = "Arch_Packed";
        public const string ArchQuarterFormat = "Arch_QuarterFormat";
        public const string ArchRange2Months = "Arch_Range2Months";
        public const string ArchRange6Months = "Arch_Range6Months";
        public const string ArchRangeQuarter = "Arch_RangeQuarter";
        public const string ArchRangeTip = "Arch_RangeTip";
        public const string ArchRangeYear = "Arch_RangeYear";
        public const string ArchToMonth = "Arch_ToMonth";
        public const string AdminShowRetired = "Admin_ShowRetired";
        public const string RepKpiDone = "Rep_KpiDone";
        public const string RepKpiArea = "Rep_KpiArea";
        public const string RepKpiLatest = "Rep_KpiLatest";
        public const string RepReconcile = "Rep_Reconcile";
        public const string RepReconcileOk = "Rep_ReconcileOk";
        public const string RepHistoryTitle = "Rep_HistoryTitle";
        public const string RepColRevision = "Rep_ColRevision";
        public const string RepColCreatedAt = "Rep_ColCreatedAt";
        public const string RepColOrders = "Rep_ColOrders";
        public const string RepFinalizeConfirm = "Rep_FinalizeConfirm";
        public const string RepFinalizeEmpty = "Rep_FinalizeEmpty";
        public const string RepFinalizeNotOver = "Rep_FinalizeNotOver";
        public const string FilterColumnTip = "Filter_ColumnTip";
        public const string AdminPrinterCodeCol = "Admin_PrinterCodeCol";
        public const string AdminFinishName = "Admin_FinishName";
        public const string AdminSessionLastZone = "Admin_SessionLastZone";
        public const string AdminRetiredSuffix = "Admin_RetiredSuffix";
        public const string AdminNewMaterial = "Admin_NewMaterial";
        public const string AdminAddMaterial = "Admin_AddMaterial";
        public const string ArchListTabTip = "Arch_ListTabTip";
        public const string ArchFilterNotApplied = "Arch_FilterNotApplied";
        public const string ArchLoadFailed = "Arch_LoadFailed";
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
        public const string BtnDeleteDraft = "Btn_DeleteDraft";
        public const string BtnOpenFile = "Btn_OpenFile";
        public const string BtnLoadMore = "Btn_LoadMore";
        public const string BtnFinalizeMonth = "Btn_FinalizeMonth";
        public const string BtnExportMonthXlsx = "Btn_ExportMonthXlsx";
        public const string BtnExportFilteredXlsx = "Btn_ExportFilteredXlsx";
        public const string BtnSettings = "Btn_Settings";
        public const string BtnLogout = "Btn_Logout";
        public const string BtnToggleTheme = "Btn_ToggleTheme";
        public const string BtnApplyFilter = "Btn_ApplyFilter";
        public const string BtnNewOrderShort = "Btn_NewOrderShort";
        public const string BtnCreateDraftShort = "Btn_CreateDraftShort";
        public const string BtnSaveReason = "Btn_SaveReason";
        public const string BtnFinalizeMonthShort = "Btn_FinalizeMonthShort";
        public const string ReportFinalizeConfirm = "Report_FinalizeConfirm";
        public const string BtnExportExcelShort = "Btn_ExportExcelShort";
        public const string BtnSaveShort = "Btn_SaveShort";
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
        public const string ColPrinterMaterial = "Col_PrinterMaterial";
        public const string ColDimensions = "Col_Dimensions";
        public const string ColQuantity = "Col_Quantity";
        public const string ColAreaM2 = "Col_AreaM2";
        public const string ColFileVersion = "Col_FileVersion";
        public const string ColStatus = "Col_Status";
        public const string ColDs923 = "Col_Ds923";
        public const string ColDs918 = "Col_Ds918";
        public const string ColSeenAt = "Col_SeenAt";
        public const string ColExpectedDelivery = "Col_ExpectedDelivery";
        public const string ColExpectedDeliveryShort = "Col_ExpectedDeliveryShort";
        public const string DeliveryPickerUnscheduled = "DeliveryPicker_Unscheduled";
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
        public const string DetailReceivedDateShort = "Detail_ReceivedDateShort";
        public const string InspectorDeliveryBeforeReceived = "Inspector_DeliveryBeforeReceived";
        public const string InspectorDimensionsExceedPrinter = "Inspector_DimensionsExceedPrinter";
        public const string InspectorUnsavedBlocksSelection = "Inspector_UnsavedBlocksSelection";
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
        public const string SmbStatusUnverified = "Smb_StatusUnverified";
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
        public const string AdminDeleteHardConfirm = "Admin_DeleteHardConfirm";
        public const string AdminDeleteArchiveConfirm = "Admin_DeleteArchiveConfirm";
        public const string AdminCatalogConflict = "Admin_CatalogConflict";
        public const string AdminMaterialCreatedLinkPending = "Admin_MaterialCreatedLinkPending";
        public const string AdminArchivedSuffix = "Admin_ArchivedSuffix";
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

        public const string DialogReasonTitle = "Dialog_ReasonTitle";
        public const string DialogReasonCode = "Dialog_ReasonCode";
        public const string DialogReasonText = "Dialog_ReasonText";
        public const string DialogReasonRequired = "Dialog_ReasonRequired";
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

        public const string NavCollapse = "Nav_Collapse";
        public const string NavExpand = "Nav_Expand";

        public const string KpiTotalOrders = "Kpi_TotalOrders";
        public const string KpiPendingOrders = "Kpi_PendingOrders";
        public const string KpiAlertOrders = "Kpi_AlertOrders";
        public const string KpiDoneOrders = "Kpi_DoneOrders";
        public const string KpiTotalArea = "Kpi_TotalArea";
        public const string KpiTotalOrdersShort = "Kpi_TotalOrdersShort";
        public const string KpiPendingShort = "Kpi_PendingShort";
        public const string KpiAlertShort = "Kpi_AlertShort";
        public const string KpiTotalAreaShort = "Kpi_TotalAreaShort";
        public const string KpiLatestReport = "Kpi_LatestReport";
        public const string KpiReconciliation = "Kpi_Reconciliation";
        public const string KpiNoSnapshot = "Kpi_NoSnapshot";
        public const string KpiSyncedOk = "Kpi_SyncedOk";
        public const string KpiHasDivergence = "Kpi_HasDivergence";

        public const string FilterQuickSearchPlaceholder = "Filter_QuickSearchPlaceholder";
        public const string FilterAll = "Filter_All";
        public const string FilterAlert = "Filter_Alert";
        public const string FilterMonthShort = "Filter_MonthShort";
        public const string FilterAssigneeShort = "Filter_AssigneeShort";
        public const string FilterPerformerShort = "Filter_PerformerShort";
        public const string FilterScopeMineShort = "Filter_ScopeMineShort";

        public const string ReportPeriodShort = "Report_PeriodShort";
        public const string AdminStatusCol = "Admin_StatusCol";
        public const string AdminStateOn = "Admin_StateOn";
        public const string AdminStateOff = "Admin_StateOff";
        public const string SettingsAdvancedSection = "Settings_AdvancedSection";
        public const string DropzoneShortTitle = "Dropzone_ShortTitle";
        public const string DropzoneCompactHint = "Dropzone_CompactHint";

        public const string DropzoneReadyCountFormat = "Dropzone_ReadyCountFormat";
        public const string DropzoneDragToOrderHint = "Dropzone_DragToOrderHint";
        public const string DropzoneEmpty = "Dropzone_Empty";

        public const string DetailMoreActions = "Detail_MoreActions";
        public const string DetailOpenHistoryDrawer = "Detail_OpenHistoryDrawer";
        public const string DetailEmptyState = "Detail_EmptyState";

        public const string ReportChartsTitle = "Report_ChartsTitle";
        public const string ReportChartByOperator = "Report_ChartByOperator";
        public const string ReportChartByPrinter = "Report_ChartByPrinter";
        public const string ReportChartEmpty = "Report_ChartEmpty";

        public const string AdminPrinterCodePlaceholder = "Admin_PrinterCodePlaceholder";
        public const string AdminPrinterNamePlaceholder = "Admin_PrinterNamePlaceholder";
        public const string AdminPrinterWidthPlaceholder = "Admin_PrinterWidthPlaceholder";
        public const string AdminMaterialPlaceholder = "Admin_MaterialPlaceholder";
        public const string AdminPostProcessPlaceholder = "Admin_PostProcessPlaceholder";
        public const string AdminSearchCatalogPlaceholder = "Admin_SearchCatalogPlaceholder";
        public const string AdminSearchSessionsPlaceholder = "Admin_SearchSessionsPlaceholder";
        public const string AdminSessionDisplayName = "Admin_SessionDisplayName";
        public const string AdminSessionCreatedAt = "Admin_SessionCreatedAt";
        public const string AdminActionDeactivate = "Admin_ActionDeactivate";
        public const string AdminActionActivate = "Admin_ActionActivate";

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
        public const string TrayActorTooltip = "Tray_ActorTooltip";
        public const string TrayExit = "Tray_Exit";
        public const string TrayUrgentTitle = "Tray_UrgentTitle";
        public const string TraySessionRevoked = "Tray_SessionRevoked";
        public const string TrayRoleMappingReauth = "Tray_RoleMappingReauth";
        public const string TrayRoleMappingNotSaved = "Tray_RoleMappingNotSaved";
        public const string TrayRoleMappingUnknown = "Tray_RoleMappingUnknown";

        public const string ExportMetaRowScopeManualFormat = "ExportMeta_RowScopeManualFormat";
        public const string MsgBatchSummaryFormat = "Msg_BatchSummaryFormat";
        public const string MsgBatchSmbCopiedFormat = "Msg_BatchSmbCopiedFormat";
        public const string MsgBatchSmbSkippedFormat = "Msg_BatchSmbSkippedFormat";
        public const string MsgDuplicatePendingChecking = "Msg_DuplicatePendingChecking";
        public const string MsgDuplicatePendingUncertain = "Msg_DuplicatePendingUncertain";
        public const string MsgBatchUnprocessedFormat = "Msg_BatchUnprocessedFormat";
        public const string MsgStagedMissingPrunedFormat = "Msg_StagedMissingPrunedFormat";

        public const string BatchSelectedCountFormat = "Batch_SelectedCountFormat";
        public const string BatchHiddenCountFormat = "Batch_HiddenCountFormat";
        public const string BatchClearAll = "Batch_ClearAll";
        public const string BatchPublish = "Batch_Publish";
        public const string BatchAssignPerformer = "Batch_AssignPerformer";
        public const string BatchEditMenu = "Batch_EditMenu";
        public const string BatchUtilityMenu = "Batch_UtilityMenu";
        public const string BatchLifecycleMenu = "Batch_LifecycleMenu";
        public const string BatchFillDrafts = "Batch_FillDrafts";
        public const string BatchEditCustomer = "Batch_EditCustomer";
        public const string BatchEditReceivedDate = "Batch_EditReceivedDate";
        public const string BatchChangePrinter = "Batch_ChangePrinter";
        public const string BatchEditMaterialPostProcess = "Batch_EditMaterialPostProcess";
        public const string BatchEditNotes = "Batch_EditNotes";
        public const string BatchDuplicate = "Batch_Duplicate";
        public const string BatchExportSelected = "Batch_ExportSelected";
        public const string BatchCopySmb = "Batch_CopySmb";
        public const string BatchComplete = "Batch_Complete";
        public const string BatchCancel = "Batch_Cancel";
        public const string BatchReopen = "Batch_Reopen";
        public const string BatchDeleteDrafts = "Batch_DeleteDrafts";
        public const string BatchSoftDelete = "Batch_SoftDelete";
        public const string BatchWorkshopComplete = "Batch_WorkshopComplete";
        public const string BatchConfirmPrintedWarning = "Batch_ConfirmPrintedWarning";
        public const string BatchConfirmUpdatedVersions = "Batch_ConfirmUpdatedVersions";
        public const string MsgManualFileGenerationUnavailable = "Msg_ManualFileGenerationUnavailable";
        public const string BatchExcludedUnavailableFormat = "Batch_ExcludedUnavailableFormat";
        public const string BatchRemoveItem = "Batch_RemoveItem";
        public const string AdminRevokeSelectedFormat = "Admin_RevokeSelectedFormat";
        public const string AdminRevokeSelectedTitle = "Admin_RevokeSelectedTitle";
        public const string BatchAcknowledgeUncertainDup = "Batch_AcknowledgeUncertainDup";
        public const string BatchDialogTitleFormat = "Batch_DialogTitleFormat";
        public const string BatchExcludedPublishedFormat = "Batch_ExcludedPublishedFormat";
        public const string BatchKeepSourceDate = "Batch_KeepSourceDate";
        public const string BatchPostProcessReplace = "Batch_PostProcessReplace";
        public const string BatchPostProcessAdd = "Batch_PostProcessAdd";
        public const string BatchPostProcessRemove = "Batch_PostProcessRemove";
        public const string BatchNotesAppend = "Batch_NotesAppend";
        public const string BatchNotesReplace = "Batch_NotesReplace";
        public const string BatchConfirmBtn = "Batch_ConfirmBtn";
        public const string BatchApplyCustomer = "Batch_ApplyCustomer";
        public const string BatchApplyReceivedDate = "Batch_ApplyReceivedDate";
        public const string BatchApplyPerformer = "Batch_ApplyPerformer";
        public const string BatchApplyPrinter = "Batch_ApplyPrinter";
        public const string BatchApplyMaterial = "Batch_ApplyMaterial";
        public const string BatchApplyPostProcess = "Batch_ApplyPostProcess";
        public const string BatchApplyNotes = "Batch_ApplyNotes";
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
        public const string ConfirmDeleteDraft = "Confirm_DeleteDraft";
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

        public const string ColReceivedDate = "Col_ReceivedDate";
        public const string ColActions = "Col_Actions";
        public const string ColRank = "Col_Rank";
        public const string ColPostProcesses = "Col_PostProcesses";
        public const string ColOrderCount = "Col_OrderCount";
        public const string ColSharePct = "Col_SharePct";
        public const string ColDoneAt = "Col_DoneAt";
        public const string DetailDoneAtReasonRequired = "Detail_DoneAtReasonRequired";
        public const string DetailDoneAtOutOfRange = "Detail_DoneAtOutOfRange";
        public const string ColRevokedInfo = "Col_RevokedInfo";

        public const string FilterColumnTitle = "Filter_ColumnTitle";
        public const string FilterExpressionPlaceholder = "Filter_ExpressionPlaceholder";
        public const string FilterExpressionHint = "Filter_ExpressionHint";
        public const string FilterSelectAll = "Filter_SelectAll";
        public const string FilterBlankItem = "Filter_BlankItem";
        public const string FilterSearchValues = "Filter_SearchValues";
        public const string FilterApply = "Filter_Apply";
        public const string FilterClearColumn = "Filter_ClearColumn";
        public const string FilterClearAll = "Filter_ClearAll";
        public const string FilterServerScopeSection = "Filter_ServerScopeSection";
        public const string FilterLoadedTableSection = "Filter_LoadedTableSection";
        public const string FilterServerSearchBtn = "Filter_ServerSearchBtn";
        public const string FilterShowingRowsFormat = "Filter_ShowingRowsFormat";
        public const string FilterResetDefaultColumns = "Filter_ResetDefaultColumns";

        public const string FilterOpContains = "FilterOp_Contains";
        public const string FilterOpNotContains = "FilterOp_NotContains";
        public const string FilterOpEquals = "FilterOp_Equals";
        public const string FilterOpNotEquals = "FilterOp_NotEquals";
        public const string FilterOpStartsWith = "FilterOp_StartsWith";
        public const string FilterOpEndsWith = "FilterOp_EndsWith";
        public const string FilterOpWildcard = "FilterOp_Wildcard";
        public const string FilterOpGreaterThan = "FilterOp_GreaterThan";
        public const string FilterOpGreaterOrEqual = "FilterOp_GreaterOrEqual";
        public const string FilterOpLessThan = "FilterOp_LessThan";
        public const string FilterOpLessOrEqual = "FilterOp_LessOrEqual";
        public const string FilterOpBetween = "FilterOp_Between";
        public const string FilterOpOnDay = "FilterOp_OnDay";
        public const string FilterOpNotOnDay = "FilterOp_NotOnDay";
        public const string FilterOpAfter = "FilterOp_After";
        public const string FilterOpOnOrAfter = "FilterOp_OnOrAfter";
        public const string FilterOpBefore = "FilterOp_Before";
        public const string FilterOpOnOrBefore = "FilterOp_OnOrBefore";
        public const string FilterOpToday = "FilterOp_Today";
        public const string FilterOpYesterday = "FilterOp_Yesterday";
        public const string FilterOpLast7Days = "FilterOp_Last7Days";
        public const string FilterOpThisMonth = "FilterOp_ThisMonth";
        public const string FilterOpLastMonth = "FilterOp_LastMonth";
        public const string FilterOpIsBlank = "FilterOp_IsBlank";
        public const string FilterOpIsNotBlank = "FilterOp_IsNotBlank";

        public const string FilterErrInvalidSyntax = "FilterErr_InvalidSyntax";
        public const string FilterErrUnclosedQuote = "FilterErr_UnclosedQuote";
        public const string FilterErrInvalidNumber = "FilterErr_InvalidNumber";
        public const string FilterErrInvalidDate = "FilterErr_InvalidDate";
        public const string FilterErrReversedRange = "FilterErr_ReversedRange";
        public const string FilterErrUnsupportedOperator = "FilterErr_UnsupportedOperator";

        public const string AdminSubTabPrinters = "AdminSubTab_Printers";
        public const string AdminSubTabMaterials = "AdminSubTab_Materials";
        public const string AdminSubTabPostProcesses = "AdminSubTab_PostProcesses";
        public const string AdminSubTabCrossStats = "AdminSubTab_CrossStats";
        public const string AdminSubTabSystem = "AdminSubTab_System";
        public const string AdminReadOnlyBadge = "Admin_ReadOnlyBadge";
        public const string AdminShowInactive = "Admin_ShowInactive";
        public const string AdminEditItem = "Admin_EditItem";
        public const string AdminEditDialogTitle = "Admin_EditDialogTitle";
        public const string AdminUnsavedCompatBanner = "Admin_UnsavedCompatBanner";
        public const string AdminRevertCompat = "Admin_RevertCompat";
        public const string AdminUnsavedCompatConfirm = "Admin_UnsavedCompatConfirm";

        public const string SessionStatusActive = "SessionStatus_Active";
        public const string SessionStatusExpired = "SessionStatus_Expired";
        public const string SessionStatusRevoked = "SessionStatus_Revoked";

        public const string CrossStatsLoadBtn = "CrossStats_LoadBtn";
        public const string StatisticsFromDate = "Statistics_FromDate";
        public const string StatisticsThroughDate = "Statistics_ThroughDate";
        public const string StatisticsInvalidRange = "Statistics_InvalidRange";
        public const string StatisticsNoRowsToExport = "Statistics_NoRowsToExport";
        public const string StatisticsClearSelection = "Statistics_ClearSelection";
        public const string CrossStatsLoadMore = "CrossStats_LoadMore";
        public const string CrossStatsModeTop = "CrossStats_ModeTop";
        public const string CrossStatsModeBottom = "CrossStats_ModeBottom";
        public const string CrossStatsMetricOrders = "CrossStats_MetricOrders";
        public const string CrossStatsMetricArea = "CrossStats_MetricArea";
        public const string CrossStatsZeroUsageTitle = "CrossStats_ZeroUsageTitle";
        public const string CrossStatsTruncatedWarning = "CrossStats_TruncatedWarning";
        public const string CrossStatsZeroUsageLocked = "CrossStats_ZeroUsageLocked";
        public const string CrossStatsInvalidMonth = "CrossStats_InvalidMonth";
        public const string CrossStatsLabelNoPostProcess = "CrossStats_LabelNoPostProcess";
        public const string CrossStatsLabelUnassigned = "CrossStats_LabelUnassigned";
        public const string CrossStatsExportTitle = "CrossStats_ExportTitle";

        public const string MonthPickerPrevYear = "MonthPicker_PrevYear";
        public const string MonthPickerNextYear = "MonthPicker_NextYear";
        public const string MonthPickerSelectMonth = "MonthPicker_SelectMonth";

        public const string NewRecordAddBtn = "NewRecord_AddBtn";
        public const string NewRecordPlaceholder = "NewRecord_Placeholder";
        public const string NewRecordCreateDraftBtn = "NewRecord_CreateDraftBtn";
        public const string NewRecordCreateItemBtn = "NewRecord_CreateItemBtn";
        public const string NewRecordCustomerRequired = "NewRecord_CustomerRequired";
        public const string NewRecordCodeRequired = "NewRecord_CodeRequired";
        public const string NewRecordNameRequired = "NewRecord_NameRequired";
        public const string NewRecordMaxWidthInvalid = "NewRecord_MaxWidthInvalid";
        public const string NewRecordReceivedDateInvalid = "NewRecord_ReceivedDateInvalid";
        public const string NewRecordHiddenCreatedBanner = "NewRecord_HiddenCreatedBanner";
        public const string NewRecordRevealBtn = "NewRecord_RevealBtn";

        public const string ExportClientFilteredBtn = "ExportClient_FilteredBtn";
        public const string ExportServerDoneBtn = "ExportClient_ServerDoneBtn";
        public const string ExportServerConfirmWithFilter = "ExportClient_ServerConfirmWithFilter";
        public const string ExportMetaExportedBy = "ExportClient_MetaExportedBy";
        public const string ExportMetaExportedAt = "ExportClient_MetaExportedAt";
        public const string ExportMetaSourceTable = "ExportClient_MetaSourceTable";
        public const string ExportMetaServerFilters = "ExportClient_MetaServerFilters";
        public const string ExportMetaClientFilters = "ExportClient_MetaClientFilters";
        public const string ExportFiltersNone = "ExportClient_FiltersNone";
        public const string ExportFiltersOn = "ExportClient_FiltersOn";
        public const string ExportMetaRowScope = "ExportClient_MetaRowScope";
        public const string ExportMetaTotalAreaM2 = "ExportClient_MetaTotalAreaM2";
        public const string ExportMetaTruncatedNote = "ExportClient_MetaTruncatedNote";
        public const string ExportMetaHasMoreOrders = "ExportClient_MetaHasMoreOrders";

        public const string HiddenAlertBannerFormat = "HiddenAlert_BannerFormat";
        public const string HiddenAlertViewNow = "HiddenAlert_ViewNow";
        public const string SsePendingUpdatesBanner = "HiddenAlert_SsePendingUpdatesBanner";
        public const string SsePendingUpdatesRefresh = "HiddenAlert_SsePendingUpdatesRefresh";

        public const string DropzoneViewDetails = "Dropzone_ViewDetails";
        public const string DropzoneViewContent = "Dropzone_ViewContent";
        public const string DropzoneCtxCreateDraftFormat = "Dropzone_CtxCreateDraftFormat";
        public const string DropzoneCtxRemoveFormat = "Dropzone_CtxRemoveFormat";
        public const string DropzoneConfirmBulkCreateFormat = "Dropzone_ConfirmBulkCreateFormat";
        public const string DropzoneConfirmBulkRemoveFormat = "Dropzone_ConfirmBulkRemoveFormat";
        public const string DropzoneBatchLimitExceeded = "Dropzone_BatchLimitExceeded";
        public const string ThumbLoading = "Thumb_Loading";
        public const string ThumbNoPreview = "Thumb_NoPreview";
        public const string ThumbUnsupported = "Thumb_Unsupported";
        public const string ThumbUnavailable = "Thumb_Unavailable";
        public const string ThumbFailed = "Thumb_Failed";

        public const string TablePresentationBtn = "Table_PresentationBtn";
        public const string TableHorizontalLines = "Table_HorizontalLines";
        public const string TableVerticalLines = "Table_VerticalLines";
        public const string TableZebraRows = "Table_ZebraRows";
        public const string TableFrozenColumns = "Table_FrozenColumns";
        public const string TableFrozenNone = "Table_FrozenNone";
        public const string TableFrozenCountFormat = "Table_FrozenCountFormat";

        public const string WorkshopViewCards = "Workshop_ViewCards";
        public const string WorkshopViewTable = "Workshop_ViewTable";
        public const string WorkshopCardOpenFile = "Workshop_CardOpenFile";
        public const string WorkshopCardComplete = "Workshop_CardComplete";
        public const string WorkshopCardNoPreview = "Workshop_CardNoPreview";
        public const string WorkshopSortLabel = "Workshop_SortLabel";

        public const string HelpTitle = "Help_Title";
        public const string HelpButtonTooltip = "Help_ButtonTooltip";
        public const string HelpSearchPlaceholder = "Help_SearchPlaceholder";
        public const string HelpEmptySearch = "Help_EmptySearch";
        public const string HelpClearSearch = "Help_ClearSearch";
        public const string HelpChaptersHeader = "Help_ChaptersHeader";
        public const string HelpShortcutHint = "Help_ShortcutHint";

        public const string SettingsEndpointsHeader = "Settings_EndpointsHeader";
        public const string SettingsActiveEndpoint = "Settings_ActiveEndpoint";
        public const string SettingsSaveFailed = "Settings_SaveFailed";
        public const string SettingsEndpointOffice = "Settings_EndpointOffice";
        public const string SettingsEndpointWorkshop = "Settings_EndpointWorkshop";
        public const string SettingsEndpointRemote = "Settings_EndpointRemote";
        public const string SettingsEndpointAdd = "Settings_EndpointAdd";
        public const string SettingsEndpointDelete = "Settings_EndpointDelete";
        public const string SettingsEndpointResetDefault = "Settings_EndpointResetDefault";
        public const string SettingsEndpointDuplicateErr = "Settings_EndpointDuplicateErr";
        public const string SettingsEndpointLastDeleteErr = "Settings_EndpointLastDeleteErr";
        public const string SettingsEndpointInvalidUrlErr = "Settings_EndpointInvalidUrlErr";
        public const string SettingsEndpointLimitFormat = "Settings_EndpointLimitFormat";
        public const string SettingsTlsSha256Format = "Settings_TlsSha256Format";

        public const string ZoneOfficeLan = "Zone_office_lan";
        public const string ZoneWorkshopLan = "Zone_workshop_lan";
        public const string ZoneExternalInternet = "Zone_external_internet";
        public const string ZoneUnknown = "Zone_unknown";
        public const string ErrorNetworkZoneForbiddenLogin = "Err_network_zone_forbidden_login";
        public const string ErrorNetworkZoneForbiddenWaiting = "Err_network_zone_forbidden_waiting";
        public const string ErrorNetworkZoneForbiddenNoWorkshopRoute = "Err_network_zone_forbidden_no_workshop";
        public const string LogoutWaitingRouteNote = "Logout_WaitingRouteNote";
        public const string ColLastNetworkZone = "Col_LastNetworkZone";
        public const string ColCreatedNetworkZone = "Col_CreatedNetworkZone";
        public const string ColLastActivityNetworkZone = "Col_LastActivityNetworkZone";
        public const string ColFinalizeNetworkZone = "Col_FinalizeNetworkZone";
        public const string BtnColumns = "Btn_Columns";
        public const string ColumnRequiredForQuickAdd = "Col_RequiredForQuickAdd";

        // Web UI Lat 1: login, settings, certificate and update views; local bridge and host errors.
        public const string LoginBrandSub = "Login_BrandSub";
        public const string LoginAccount = "Login_Account";
        public const string LoginShowPassword = "Login_ShowPassword";
        public const string LoginHidePassword = "Login_HidePassword";
        public const string LoginRemember = "Login_Remember";
        public const string LoginServers = "Login_Servers";
        public const string LoginServerList = "Login_ServerList";
        public const string LoginProbeAgain = "Login_ProbeAgain";
        public const string LoginServerSettings = "Login_ServerSettings";
        public const string LoginCloseServerSettings = "Login_CloseServerSettings";
        public const string LoginNeedCredentials = "Login_NeedCredentials";
        public const string LoginRouteUnreachable = "Login_RouteUnreachable";
        public const string LoginCertPendingHint = "Login_CertPendingHint";
        public const string LoginDeploymentPendingHint = "Login_DeploymentPendingHint";
        public const string LoginCertMismatchHint = "Login_CertMismatchHint";
        public const string LoginDeploymentMismatch = "Login_DeploymentMismatch";
        public const string LoginStaleOffer = "Login_StaleOffer";
        public const string LoginSuccess = "Login_Success";
        public const string LoginSuccessFormat = "Login_SuccessFormat";
        public const string LoginLocalHostUnreachable = "Login_LocalHostUnreachable";
        public const string RouteProbing = "Route_Probing";
        public const string RouteReady = "Route_Ready";
        public const string RouteCertPending = "Route_CertPending";
        public const string RouteDeploymentPending = "Route_DeploymentPending";
        public const string RouteCertMismatch = "Route_CertMismatch";
        public const string RouteDeploymentMismatch = "Route_DeploymentMismatch";
        public const string RouteOffline = "Route_Offline";
        public const string SettingsServerName = "Settings_ServerName";
        public const string SettingsServerAddress = "Settings_ServerAddress";
        public const string SettingsMoveUpFormat = "Settings_MoveUpFormat";
        public const string SettingsMoveDownFormat = "Settings_MoveDownFormat";
        public const string SettingsEditServer = "Settings_EditServer";
        public const string SettingsDeleteServer = "Settings_DeleteServer";
        public const string SettingsLocked = "Settings_Locked";
        public const string SettingsSaveSettings = "Settings_SaveSettings";
        public const string SettingsUrlRequired = "Settings_UrlRequired";
        public const string SettingsUrlNoSpaces = "Settings_UrlNoSpaces";
        public const string SettingsUrlHttpsOnly = "Settings_UrlHttpsOnly";
        public const string SettingsUrlInvalid = "Settings_UrlInvalid";
        public const string SettingsUrlBadPort = "Settings_UrlBadPort";
        public const string SettingsUrlDuplicate = "Settings_UrlDuplicate";
        public const string SettingsDerivedNasNameFormat = "Settings_DerivedNasNameFormat";
        public const string SettingsCurrentVersion = "Settings_CurrentVersion";
        public const string SettingsCheckingVersion = "Settings_CheckingVersion";
        public const string SettingsLatestVersion = "Settings_LatestVersion";
        public const string SettingsNewVersion = "Settings_NewVersion";
        public const string SettingsCheckFailed = "Settings_CheckFailed";
        public const string SettingsStaleRoutes = "Settings_StaleRoutes";
        public const string ThemeGroup = "Theme_Group";
        public const string ThemeSystem = "Theme_System";
        public const string ThemeLightAria = "Theme_LightAria";
        public const string ThemeDarkAria = "Theme_DarkAria";
        public const string CertTitle = "Cert_Title";
        public const string CertIntroFormat = "Cert_IntroFormat";
        public const string CertServer = "Cert_Server";
        public const string CertSubject = "Cert_Subject";
        public const string CertIssuer = "Cert_Issuer";
        public const string CertValidity = "Cert_Validity";
        public const string CertFingerprint = "Cert_Fingerprint";
        public const string CertTrust = "Cert_Trust";
        public const string CertCancelEsc = "Cert_CancelEsc";
        public const string CertExpiresFormat = "Cert_ExpiresFormat";
        public const string CertMismatchTitle = "Cert_MismatchTitle";
        public const string CertMismatchIntro = "Cert_MismatchIntro";
        public const string CertPinnedFingerprint = "Cert_PinnedFingerprint";
        public const string CertObservedFingerprint = "Cert_ObservedFingerprint";
        public const string DeployTitle = "Deploy_Title";
        public const string DeployIntroFormat = "Deploy_IntroFormat";
        public const string DeployId = "Deploy_Id";
        public const string DeployConfirm = "Deploy_Confirm";
        public const string UpdateAvailablePill = "Update_AvailablePill";
        public const string UpdateAvailableTitle = "Update_AvailableTitle";
        public const string UpdateLater = "Update_Later";
        public const string UpdateChecking = "Update_Checking";
        public const string UpdateReady = "Update_Ready";
        public const string UpdatePreparing = "Update_Preparing";
        public const string UpdateReadyToHandoff = "Update_ReadyToHandoff";
        public const string UpdateHandingOff = "Update_HandingOff";
        public const string UpdateFailed = "Update_Failed";
        public const string UpdateRetry = "Update_Retry";
        public const string UpdateExit = "Update_Exit";
        public const string UpdateUnsafeLocation = "Update_UnsafeLocation";
        public const string UpdateNotApplied = "Update_NotApplied";
        public const string UpdateParentStillRunning = "Update_ParentStillRunning";
        public const string UpdateNeedsIntervention = "Update_NeedsIntervention";
        public const string ErrorOfflineOutboxLocked = "Err_offline_outbox_locked";
        public const string HostWebView2Missing = "Host_WebView2Missing";
        public const string HostWebView2Failed = "Host_WebView2Failed";
        public const string HostChromiumMissing = "Host_ChromiumMissing";
        public const string HostChromiumTooOld = "Host_ChromiumTooOld";
        public const string ErrorStaleWindow = "Err_stale_window";
        public const string ErrorStaleOffer = "Err_stale_offer";
        public const string ErrorStaleRoutes = "Err_stale_routes";
        public const string ErrorStaleView = "Err_stale_view";
        public const string ErrorPayloadTooLarge = "Err_payload_too_large";
        public const string ErrorLocalSessionInvalid = "Err_local_session_invalid";
        public const string ErrorLocalOriginRejected = "Err_local_origin_rejected";
        public const string ErrorServerUnreachable = "Err_server_unreachable";
        public const string ErrorServerUnavailable = "Err_server_unavailable";
        public const string ErrorNotFound = "Err_not_found";
        public const string ErrorNotImplemented = "Err_not_implemented";
        public const string ErrorMethodNotAllowed = "Err_method_not_allowed";
        public const string ErrorFileMissing = "Err_file_missing";
        public const string ErrorSmbUnreachable = "Err_smb_unreachable";
        public const string ErrorExportWriteFailed = "Err_export_write_failed";
        public const string ErrorDialogOpen = "Err_dialog_open";
        public const string ErrorDuplicatePendingUnreadable = "Err_duplicate_pending_unreadable";
        public const string ErrorDuplicateInProgress = "Err_duplicate_in_progress";
        public const string BatchDuplicateRepeatConfirm = "Batch_DuplicateRepeatConfirm";
        public const string UpdateHandoffFailed = "Update_HandoffFailed";
        public const string SettingsNetworkFolders = "Settings_NetworkFolders";
        public const string SettingsOfficeSanXuatUnc = "Settings_OfficeSanXuatUnc";

        // Office Web UI (Client v2 Lat 2)
        public const string OfficeAccountMenu = "Office_AccountMenu";
        public const string OfficeActionDone = "Office_ActionDone";
        public const string OfficeAskCancelFormat = "Office_AskCancelFormat";
        public const string OfficeAskCancelManyFormat = "Office_AskCancelManyFormat";
        public const string OfficeAskCompleteFormat = "Office_AskCompleteFormat";
        public const string OfficeAskDeleteDraftFormat = "Office_AskDeleteDraftFormat";
        public const string OfficeAskDeleteDraftsFormat = "Office_AskDeleteDraftsFormat";
        public const string OfficeAskDuplicateFormat = "Office_AskDuplicateFormat";
        public const string OfficeAskDuplicateManyFormat = "Office_AskDuplicateManyFormat";
        public const string OfficeAskReopenFormat = "Office_AskReopenFormat";
        public const string OfficeAskReopenManyFormat = "Office_AskReopenManyFormat";
        public const string OfficeAskSoftDeleteFormat = "Office_AskSoftDeleteFormat";
        public const string OfficeAskSoftDeleteManyFormat = "Office_AskSoftDeleteManyFormat";
        public const string OfficeAskSoftDeleteManyOpenFormat = "Office_AskSoftDeleteManyOpenFormat";
        public const string OfficeAskSoftDeleteOpenFormat = "Office_AskSoftDeleteOpenFormat";
        public const string OfficeAddSort = "Office_AddSort";
        public const string OfficeAgendaEmpty = "Office_AgendaEmpty";
        public const string OfficeAgendaEmptyMulti = "Office_AgendaEmptyMulti";
        public const string OfficeBatchStatus = "Office_BatchStatus";
        public const string OfficeClearFilters = "Office_ClearFilters";
        public const string OfficeClearSorts = "Office_ClearSorts";
        public const string OfficeColArea = "Office_Col_Area";
        public const string OfficeColAssignee = "Office_Col_Assignee";
        public const string OfficeColDs918 = "Office_Col_Ds918";
        public const string OfficeColDs923 = "Office_Col_Ds923";
        public const string OfficeColDue = "Office_Col_Due";
        public const string OfficeColSeenAt = "Office_Col_SeenAt";
        public const string OfficeColTime = "Office_Col_Time";
        public const string OfficeCollapse = "Office_Collapse";
        public const string OfficeCollapseFilter = "Office_CollapseFilter";
        public const string OfficeColumnOptions = "Office_ColumnOptions";
        public const string OfficeCalendarTitleFormat = "Office_CalendarTitleFormat";
        public const string OfficeConfirmEnter = "Office_ConfirmEnter";
        public const string OfficeConflictField = "Office_ConflictField";
        public const string OfficeConflictMine = "Office_ConflictMine";
        public const string OfficeConflictTitle = "Office_ConflictTitle";
        public const string OfficeCreateDraftTip = "Office_CreateDraftTip";
        public const string OfficeCreateDraftsFromTray = "Office_CreateDraftsFromTray";
        public const string OfficeCustomerPlaceholder = "Office_CustomerPlaceholder";
        public const string OfficeCustomerRequired = "Office_CustomerRequired";
        public const string OfficeDateRangeDays = "Office_DateRangeDays";
        public const string OfficeDatesFewFormat = "Office_DatesFewFormat";
        public const string OfficeThisWeek = "Office_ThisWeek";
        public const string OfficeDatesSelected = "Office_DatesSelected";
        public const string OfficeDayTip = "Office_DayTip";
        public const string OfficeDayTipEmpty = "Office_DayTipEmpty";
        public const string OfficeDeleteDraft = "Office_DeleteDraft";
        public const string OfficeDimsQty = "Office_DimsQty";
        public const string OfficeDiscardConfirm = "Office_DiscardConfirm";
        public const string OfficeDoneCancel = "Office_DoneCancel";
        public const string OfficeDoneDelete = "Office_DoneDelete";
        public const string OfficeDonePublish = "Office_DonePublish";
        public const string OfficeDoneReopen = "Office_DoneReopen";
        public const string OfficeDoneSoftDelete = "Office_DoneSoftDelete";
        public const string OfficeDowFri = "Office_Dow_Fri";
        public const string OfficeDowMon = "Office_Dow_Mon";
        public const string OfficeDowSat = "Office_Dow_Sat";
        public const string OfficeDowSun = "Office_Dow_Sun";
        public const string OfficeDowThu = "Office_Dow_Thu";
        public const string OfficeDowTue = "Office_Dow_Tue";
        public const string OfficeDowWed = "Office_Dow_Wed";
        public const string OfficeDeleteDraftHeld = "Office_DeleteDraftHeld";
        public const string OfficeDeleteDraftsSkipped = "Office_DeleteDraftsSkipped";
        public const string OfficeDraftCreated = "Office_DraftCreated";
        public const string OfficeDraftsCreated = "Office_DraftsCreated";
        public const string OfficeDropzoneTitle = "Office_DropzoneTitle";
        public const string OfficeDueBeforeReceived = "Office_DueBeforeReceived";
        public const string OfficeDueDate = "Office_DueDate";
        public const string OfficeDueTime = "Office_DueTime";
        public const string OfficeEmptyOrders = "Office_EmptyOrders";
        public const string OfficeEmptyTray = "Office_EmptyTray";
        public const string OfficeEnterToFilter = "Office_EnterToFilter";
        public const string OfficeExclude = "Office_Exclude";
        public const string OfficeExpand = "Office_Expand";
        public const string OfficeExpandFilter = "Office_ExpandFilter";
        public const string OfficeExportSaved = "Office_ExportSaved";
        public const string OfficeExportedPicked = "Office_ExportedPicked";
        public const string OfficeExportedRows = "Office_ExportedRows";
        public const string OfficeExportTip = "Office_ExportTip";
        public const string OfficeExportTruncated = "Office_ExportTruncated";
        public const string OfficeExportUnsynced = "Office_ExportUnsynced";
        public const string OfficeFilePath = "Office_FilePath";
        public const string OfficeFileReplaced = "Office_FileReplaced";
        public const string OfficeFilesReceived = "Office_FilesReceived";
        public const string OfficeFilesRemoved = "Office_FilesRemoved";
        public const string OfficeFilterAddPlaceholder = "Office_FilterAddPlaceholder";
        public const string OfficeFilterErrAt = "Office_FilterErrAt";
        public const string OfficeFilterErrBadEscape = "Office_FilterErr_bad_escape";
        public const string OfficeFilterErrBadOperator = "Office_FilterErr_bad_operator";
        public const string OfficeFilterErrInvalidDate = "Office_FilterErr_invalid_date";
        public const string OfficeFilterErrInvalidNumber = "Office_FilterErr_invalid_number";
        public const string OfficeFilterErrInvalidRange = "Office_FilterErr_invalid_range";
        public const string OfficeFilterErrInvalidValue = "Office_FilterErr_invalid_value";
        public const string OfficeFilterErrMissingValue = "Office_FilterErr_missing_value";
        public const string OfficeFilterErrUnclosedQuote = "Office_FilterErr_unclosed_quote";
        public const string OfficeFilterErrUnknownField = "Office_FilterErr_unknown_field";
        public const string OfficeFilterPlaceholder = "Office_FilterPlaceholder";
        public const string OfficeFilterStatus = "Office_FilterStatus";
        public const string OfficeFreeze = "Office_Freeze";
        public const string OfficeFrozenTip = "Office_FrozenTip";
        public const string OfficeHasData = "Office_HasData";
        public const string OfficeHideColumn = "Office_HideColumn";
        public const string OfficeHistEvents = "Office_HistEvents";
        public const string OfficeHistNoEvents = "Office_HistNoEvents";
        public const string OfficeHistNoVersions = "Office_HistNoVersions";
        public const string OfficeHistVersions = "Office_HistVersions";
        public const string OfficeImportFiles = "Office_ImportFiles";
        public const string OfficeInspectorEmpty = "Office_InspectorEmpty";
        public const string OfficeKeepMine = "Office_KeepMine";
        public const string OfficeLast7Days = "Office_Last7Days";
        public const string OfficeLoading = "Office_Loading";
        public const string OfficeMaterial = "Office_Material";
        public const string OfficeMaterialKept = "Office_MaterialKept";
        public const string OfficeMaterialRetired = "Office_MaterialRetired";
        public const string OfficeMe = "Office_Me";
        public const string OfficeMonthShortFormat = "Office_MonthShortFormat";
        public const string OfficeMonthYearFormat = "Office_MonthYearFormat";
        public const string OfficeNext7Days = "Office_Next7Days";
        public const string OfficeNextWeek = "Office_NextWeek";
        public const string OfficeNoData = "Office_NoData";
        public const string OfficeNone = "Office_None";
        public const string OfficeNotePlaceholder = "Office_NotePlaceholder";
        public const string OfficeOpAnd = "Office_OpAnd";
        public const string OfficeOpOr = "Office_OpOr";
        public const string OfficeOpenFileExt = "Office_OpenFileExt";
        public const string OfficeOrderRemoved = "Office_OrderRemoved";
        public const string OfficeOrderChangedReview = "Office_OrderChangedReview";
        public const string OfficeOtherDate = "Office_OtherDate";
        public const string OfficeOverdue = "Office_Overdue";
        public const string OfficePathOutsideRoot = "Office_PathOutsideRoot";
        public const string OfficePinDropzone = "Office_PinDropzone";
        public const string OfficePinInspector = "Office_PinInspector";
        public const string OfficePickOnCalendar = "Office_PickOnCalendar";
        public const string OfficePickSeveral = "Office_PickSeveral";
        public const string OfficePrevWeek = "Office_PrevWeek";
        public const string OfficePrinterUnprinted = "Office_PrinterUnprinted";
        public const string OfficeQuarterFormat = "Office_QuarterFormat";
        public const string OfficeReadOnlyCol = "Office_ReadOnlyCol";
        public const string OfficeReadOnlyColTip = "Office_ReadOnlyColTip";
        public const string OfficeRemove = "Office_Remove";
        public const string OfficeRemoveCondition = "Office_RemoveCondition";
        public const string OfficePickCustom = "Office_PickCustom";
        public const string OfficePickFiles = "Office_PickFiles";
        public const string OfficeRemoveFile = "Office_RemoveFile";
        public const string OfficeRemoveFilesConfirm = "Office_RemoveFilesConfirm";
        public const string OfficeReplaceConfirm = "Office_ReplaceConfirm";
        public const string OfficePaneHide = "Office_PaneHide";
        public const string OfficePaneHiddenCalendar = "Office_PaneHidden_Calendar";
        public const string OfficePaneHiddenCalendarAgenda = "Office_PaneHidden_CalendarAgenda";
        public const string OfficePaneHiddenDropzone = "Office_PaneHidden_Dropzone";
        public const string OfficePaneHiddenFinishes = "Office_PaneHidden_Finishes";
        public const string OfficePaneHiddenInspector = "Office_PaneHidden_Inspector";
        public const string OfficePaneHiddenPrinters = "Office_PaneHidden_Printers";
        public const string OfficePaneHiddenSnapshots = "Office_PaneHidden_Snapshots";
        public const string OfficePaneMoved = "Office_PaneMoved";
        public const string OfficePaneMoveHere = "Office_PaneMoveHere";
        public const string OfficePaneShowCalendar = "Office_PaneShow_Calendar";
        public const string OfficePaneShowCalendarAgenda = "Office_PaneShow_CalendarAgenda";
        public const string OfficePaneShowFinishes = "Office_PaneShow_Finishes";
        public const string OfficePaneShowPrinters = "Office_PaneShow_Printers";
        public const string OfficeResizeCalendar = "Office_ResizeCalendar";
        public const string OfficeResizeDropzone = "Office_ResizeDropzone";
        public const string OfficeResizeInspector = "Office_ResizeInspector";
        public const string OfficeResizePrinters = "Office_ResizePrinters";
        public const string OfficeResizeSnapshots = "Office_ResizeSnapshots";
        public const string OfficeSaveConfirm = "Office_SaveConfirm";
        public const string OfficeRowSaved = "Office_RowSaved";
        public const string OfficeSaved = "Office_Saved";
        public const string OfficeScope = "Office_Scope";
        public const string OfficeScopeAllServer = "Office_Scope_AllServer";
        public const string OfficeScopeMonth = "Office_Scope_Month";
        public const string OfficeScopeQuarter = "Office_Scope_Quarter";
        public const string OfficeScopeWeek = "Office_Scope_Week";
        public const string OfficeSelectedOrders = "Office_SelectedOrders";
        public const string OfficeSidebarCollapse = "Office_SidebarCollapse";
        public const string OfficeSidebarExpand = "Office_SidebarExpand";
        public const string OfficeSidebarOpen = "Office_SidebarOpen";
        public const string OfficeSizeInvalid = "Office_SizeInvalid";
        public const string OfficeStatusReady = "Office_Status_ready";
        public const string OfficeTabHistory = "Office_TabHistory";
        public const string OfficeTabInfo = "Office_TabInfo";
        public const string OfficeThemeInUseFormat = "Office_ThemeInUseFormat";
        public const string OfficeThemeMachine = "Office_ThemeMachine";
        public const string OfficeTodayWithDate = "Office_TodayWithDate";
        public const string OfficeToggleAndOr = "Office_ToggleAndOr";
        public const string OfficeTotalArea = "Office_TotalArea";
        public const string OfficeTipComplete = "Office_TipComplete";
        public const string OfficeTipPublish = "Office_TipPublish";
        public const string OfficeTipReopen = "Office_TipReopen";
        public const string OfficeTipSoftDelete = "Office_TipSoftDelete";
        public const string OfficeUnfreeze = "Office_Unfreeze";
        public const string OfficeUnits = "Office_Units";
        public const string OfficeUnpinDropzone = "Office_UnpinDropzone";
        public const string OfficeUnpinInspector = "Office_UnpinInspector";
        public const string OfficeUseServer = "Office_UseServer";
        public const string OfficeVisibleColumns = "Office_VisibleColumns";
        public const string OfficeWidthExceeds = "Office_WidthExceeds";
        public const string OfficeWildcard = "Office_Wildcard";
        public const string OfficeZoneShort = "Office_ZoneShort";
        public const string OfficeAreaColUnit = "Office_AreaColUnit";
        public const string OfficeAsc = "Office_Asc";
        public const string OfficeBatchChangePrinterConfirm = "Office_BatchChangePrinterConfirm";
        public const string OfficeBatchClearTip = "Office_BatchClearTip";
        public const string OfficeBatchDeleteDrafts = "Office_BatchDeleteDrafts";
        public const string OfficeBatchPerformer = "Office_BatchPerformer";
        public const string OfficeBatchPerformerConfirm = "Office_BatchPerformerConfirm";
        public const string OfficeBatchPerformerPublishedConfirm = "Office_BatchPerformerPublishedConfirm";
        public const string OfficeBatchPerformerTip = "Office_BatchPerformerTip";
        public const string OfficeBatchPrinterTip = "Office_BatchPrinterTip";
        public const string OfficeBatchPublishTip = "Office_BatchPublishTip";
        public const string OfficeBatchResultOk = "Office_BatchResultOk";
        public const string OfficeBatchResultPending = "Office_BatchResultPending";
        public const string OfficeBatchResultTitle = "Office_BatchResultTitle";
        public const string OfficeBatchRunning = "Office_BatchRunning";
        public const string OfficeBatchStatusTip = "Office_BatchStatusTip";
        public const string OfficeChipTextTip = "Office_ChipTextTip";
        public const string OfficeChipTip = "Office_ChipTip";
        public const string OfficeClearDate = "Office_ClearDate";
        public const string OfficeClearGroup = "Office_ClearGroup";
        public const string OfficeColFrozen = "Office_ColFrozen";
        public const string OfficeColMoved = "Office_ColMoved";
        public const string OfficeColUnfrozen = "Office_ColUnfrozen";
        public const string OfficeDesc = "Office_Desc";
        public const string OfficeDeselectAllCols = "Office_DeselectAllCols";
        public const string OfficeDimUnit = "Office_DimUnit";
        public const string OfficeDragReorder = "Office_DragReorder";
        public const string OfficeEditMore = "Office_EditMore";
        public const string OfficeEditPartial = "Office_EditPartial";
        public const string OfficeFilterByValue = "Office_FilterByValue";
        public const string OfficeFilterErrUnquotedParen = "Office_FilterErr_unquoted_paren";
        public const string OfficeFilterTitle = "Office_FilterTitle";
        public const string OfficeFilteredTip = "Office_FilteredTip";
        public const string OfficeFindHas = "Office_FindHas";
        public const string OfficeFindNo = "Office_FindNo";
        public const string OfficeFitColumn = "Office_FitColumn";
        public const string OfficeFrom = "Office_From";
        public const string OfficeGridHelp = "Office_GridHelp";
        public const string OfficeGroupByValue = "Office_GroupByValue";
        public const string OfficeGroupCollapse = "Office_GroupCollapse";
        public const string OfficeGroupCollapseAll = "Office_GroupCollapseAll";
        public const string OfficeGroupCollapseOne = "Office_GroupCollapseOne";
        public const string OfficeGroupExpand = "Office_GroupExpand";
        public const string OfficeGroupExpandAll = "Office_GroupExpandAll";
        public const string OfficeGroupExpandOne = "Office_GroupExpandOne";
        public const string OfficeGroupMenu = "Office_GroupMenu";
        public const string OfficeGroupSelectAll = "Office_GroupSelectAll";
        public const string OfficeGroupTitle = "Office_GroupTitle";
        public const string OfficeGroupedByValue = "Office_GroupedByValue";
        public const string OfficeGroupedTip = "Office_GroupedTip";
        public const string OfficeInRange = "Office_InRange";
        public const string OfficeInclude = "Office_Include";
        public const string OfficeLayoutSaveFailed = "Office_LayoutSaveFailed";
        public const string OfficeMoveLeft = "Office_MoveLeft";
        public const string OfficeMoveRight = "Office_MoveRight";
        public const string OfficeNoValues = "Office_NoValues";
        public const string OfficeNum10to30 = "Office_Num_10to30";
        public const string OfficeNumEq2 = "Office_Num_eq2";
        public const string OfficeNumFrom20 = "Office_Num_from20";
        public const string OfficeNumGe15 = "Office_Num_ge15";
        public const string OfficeNumGt10 = "Office_Num_gt10";
        public const string OfficeNumLe20 = "Office_Num_le20";
        public const string OfficeNumLt10 = "Office_Num_lt10";
        public const string OfficeNumTo15 = "Office_Num_to15";
        public const string OfficeOpAfter = "Office_Op_after";
        public const string OfficeOpBefore = "Office_Op_before";
        public const string OfficeOpEnds = "Office_Op_ends";
        public const string OfficeOpExact = "Office_Op_exact";
        public const string OfficeOpStarts = "Office_Op_starts";
        public const string OfficeOtherPerformer = "Office_OtherPerformer";
        public const string OfficeResetColumns = "Office_ResetColumns";
        public const string OfficeSelectAllCols = "Office_SelectAllCols";
        public const string OfficeSortAsc = "Office_SortAsc";
        public const string OfficeSortDesc = "Office_SortDesc";
        public const string OfficeSortFlipTip = "Office_SortFlipTip";
        public const string OfficeSortedAsc = "Office_SortedAsc";
        public const string OfficeSortedDesc = "Office_SortedDesc";
        public const string OfficeTextPlaceholder = "Office_TextPlaceholder";
        public const string OfficeTo = "Office_To";
        public const string OfficeUngroup = "Office_Ungroup";
        public const string OfficeUnitCm = "Office_Unit_cm";
        public const string OfficeUnitM = "Office_Unit_m";
        public const string OfficeUnitMm = "Office_Unit_mm";
        public const string OfficeUnitsTip = "Office_UnitsTip";
        public const string OfficeValuePlaceholder = "Office_ValuePlaceholder";
        public const string OfficeCalendarLoadFailed = "Office_CalendarLoadFailed";
        public const string OfficeLoadFailed = "Office_LoadFailed";
        public const string OfficeLoadKept = "Office_LoadKept";
        public const string OfficeCalendarTruncated = "Office_CalendarTruncated";
        public const string OfficeCalendarUnsynced = "Office_CalendarUnsynced";
        public const string OfficeDataTruncated = "Office_DataTruncated";
        public const string OfficeDataUnsynced = "Office_DataUnsynced";
        public const string OfficeIncomplete = "Office_Incomplete";
        public const string OfficeReload = "Office_Reload";
        public const string OfficeAlertMore = "Office_AlertMore";
        public const string OfficeNasOffline = "Office_NasOffline";
        public const string OfficeDupPending = "Office_DupPending";
        public const string OfficeDupRefused = "Office_DupRefused";
        public const string OfficeDupReplayed = "Office_DupReplayed";
        public const string OfficeDropInput = "Office_DropInput";
        public const string OfficeReopenEdit = "Office_ReopenEdit";
        public const string OfficeUnsavedRow = "Office_UnsavedRow";
        public const string OfficeAccountTitle = "Office_AccountTitle";
        public const string OfficeLayoutCustom = "Office_LayoutCustom";
        public const string OfficeLayoutDefault = "Office_LayoutDefault";
        public const string OfficeLayoutReset = "Office_LayoutReset";
        public const string OfficeLayoutResetDone = "Office_LayoutResetDone";
        public const string OfficeLayoutSave = "Office_LayoutSave";
        public const string OfficeLayoutSavedFormat = "Office_LayoutSavedFormat";
        public const string OfficeLayoutTitle = "Office_LayoutTitle";
        public const string OfficeLogoutDirty = "Office_LogoutDirty";
        public const string OfficeStreamLost = "Office_StreamLost";
        public const string OfficeExportEmpty = "Office_ExportEmpty";
        public const string OfficePrintFile = "Office_PrintFile";
        public const string OfficePublishFile = "Office_PublishFile";
        public const string OfficePublishIncomplete = "Office_PublishIncomplete";
        public const string OfficePublishMissing = "Office_PublishMissing";
        public const string OfficePublishRequired = "Office_PublishRequired";
        public const string OfficePublishSkipped = "Office_PublishSkipped";
        public const string OfficeExportFilterError = "Office_ExportFilterError";
        public const string OfficeFilterNotApplied = "Office_FilterNotApplied";
        public const string OfficeDupWaiting = "Office_DupWaiting";
        public const string OfficeCatalogsDown = "Office_CatalogsDown";
        public const string OfficePickRejected = "Office_PickRejected";
        public const string OfficePickWhyDirectoryNotAllowed = "Office_PickWhy_directory_not_allowed";
        public const string OfficePickWhyForbiddenSystemSegment = "Office_PickWhy_forbidden_system_segment";
        public const string OfficePickWhyInvalidPath = "Office_PickWhy_invalid_path";
        public const string OfficePickWhyNotFound = "Office_PickWhy_not_found";
        public const string OfficePickWhyOutsideXuatFile = "Office_PickWhy_outside_xuat_file";
        public const string OfficePickWhyUnsupportedExtension = "Office_PickWhy_unsupported_extension";
        public const string OfficeSuggestCount = "Office_SuggestCount";
        public const string OfficeCalendarFilter = "Office_CalendarFilter";
        public const string OfficeCalendarFilterClear = "Office_CalendarFilterClear";
        public const string SettingsUncInvalid = "Settings_UncInvalid";

        public static string NetworkZoneKey(string? zone) => zone switch
        {
            "office_lan" => ZoneOfficeLan,
            "workshop_lan" => ZoneWorkshopLan,
            "external_internet" => ZoneExternalInternet,
            _ => ZoneUnknown,
        };

        public static string ErrorKey(string errorCode) => "Err_" + errorCode;
        public static string RoleKey(string roleCode) => "Role_" + roleCode;
        /// <summary>Client only, see WebOrderProjector: a draft without a file.</summary>
        public const string NasAwaitingFile = "Nas_awaiting_file";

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
                ColNetworkZone = loc.Get(ColLastNetworkZone),
                SummaryFinalizeZone = loc.Get(ColFinalizeNetworkZone),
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
            return vn.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture);
        }
    }
}
