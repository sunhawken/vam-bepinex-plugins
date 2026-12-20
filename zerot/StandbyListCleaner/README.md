# ZeroT.StandbyListCleaner

Headless version of Wagnardsoft's **Intelligent standby list cleaner (ISLC 1.0.3.4)** that runs inside VaM (no window, nothing to start).

ISLC's logic (read from its own assembly): poll memory; if **standby list >= 1024 MB AND free memory < 1024 MB**, purge the standby list with
`NtSetSystemInformation(SystemMemoryListInformation=80, MemoryPurgeStandbyList=4)` after enabling `SeProfileSingleProcessPrivilege`.

This plugin does the same on a background thread (never touches Unity's main thread). Readings come straight from the kernel
(`NtQuerySystemInformation(80)`), verified equal to ISLC's performance counters; PDH counters are a fallback. No registry writes.

**Elevation.** Windows only lets an elevated process purge. A normal VaM isn't, so run `Setup-StandbyPurgeTask.ps1` once as administrator: it creates the task
`VaM ISLC Purge` (highest privileges) that runs ISLC's own `-purge`; the plugin starts it when a purge is due. Starting VaM as admin also works (purges in-process).
Without either, the plugin logs one warning and does nothing.

Config `BepInEx\config\com.zerot.standbylistcleaner.cfg`: `StandbyListMB`, `FreeMemoryMB`, `PollingMs`, `MinSecondsBetweenPurges`, `PauseWhileRunning`,
`DeferToIslcExe` (idle while ISLC.exe itself runs), `TimerResolutionMs` (0 = off), `PurgeTaskName`, `Active`.
