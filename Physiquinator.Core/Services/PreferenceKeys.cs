namespace Physiquinator.Core.Services;

/// <summary>Canonical preference keys shared across services. Values must not change (persisted user data).</summary>
public static class PreferenceKeys
{
    public const string ActiveProfileId = "Physiquinator.ActiveProfileId";
    public const string UserProfiles = "Physiquinator.UserProfiles";
    public const string ShowFirstTimeSeedModal = "Physiquinator.ShowFirstTimeSeedModal";
    public const string DemoDataInitialSeedCompleted = "Physiquinator.DemoDataInitialSeedCompleted";
    public const string DemoHistorySeedCompleted = "Physiquinator.DemoHistorySeedCompleted";
    public const string DemoExtrasSeedCompleted = "Physiquinator.DemoExtrasSeedCompleted";

    public const string RestAlertsEnabled = "rest_alerts_enabled";
    public const string RestNotifSoundVibration = "rest_notif_sound_vibration";
    public const string RestAddTimeSeconds = "rest_add_time_seconds";
    public const string WorkoutWakeLockMode = "workout_wake_lock_mode";
    public const string RestTimerSnapshot = "rest_timer_snapshot_v1";
    public const string ThemePreference = "physiquinator-theme-preference";
    public const string WeightUnitPreference = "physiquinator-weight-unit";
    public const string WorkoutScheduleDays = "physiquinator-workout-schedule-days";
    public const string AutoUpdateCheckEnabled = "auto_update_check_enabled";
    public const string AutoUpdateCheckUtc = "auto_update_check_utc";
    public const string AutoLocalBackupEnabled = "auto_local_backup_enabled";
    public const string AutoLocalBackupUtc = "auto_local_backup_utc";
    public const string AutoLocalBackupHash = "auto_local_backup_hash";

    public const string CloudSyncEnabled = "cloud_sync_enabled";
    public const string CloudSyncAutoEnabled = "cloud_sync_auto_enabled";
    public const string CloudSyncLastUtc = "cloud_sync_last_utc";
    public const string CloudSyncLastHash = "cloud_sync_last_hash";
    public const string CloudSyncLastRemoteMd5 = "cloud_sync_last_remote_md5";
    public const string CloudSyncAccountEmail = "cloud_sync_account_email";
    public const string CloudSyncGoogleClientId = "cloud_sync_google_client_id";
    public const string SyncPreferenceValuesSnapshot = "sync_pref_values_snapshot";
    public const string SyncPreferenceTimestamps = "sync_pref_timestamps";

    public const string AiEnabled = "physiquinator_ai_enabled";
    public const string AiProvider = "physiquinator_ai_provider";
    public const string AiBaseUrl = "physiquinator_ai_base_url";
    public const string AiApiKey = "physiquinator_ai_api_key";
    public const string AiModelName = "physiquinator_ai_model_name";
    public const string AiSystemPrompt = "physiquinator_ai_system_prompt";
    public const string AiChatHistory = "physiquinator_ai_chat_history";
}

