; Builds the setup program. Called by build-release.sh with /DVERSION and /DFILES.
Unicode true
!include MUI2.nsh
!include x64.nsh
!include LogicLib.nsh
!include StrFunc.nsh
${Using:StrFunc} StrStr
${Using:StrFunc} UnStrStr
!define SERVICE DbBackupService
!define PRODUCT "Bakvero"
!define UNKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${SERVICE}"

Name "${PRODUCT}"
OutFile "${OUT}"
RequestExecutionLevel admin
InstallDir "$PROGRAMFILES64\DbBackupService"
SetCompressor /SOLID lzma
BrandingText "${PRODUCT} ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey ProductName "${PRODUCT}"
VIAddVersionKey FileDescription "${PRODUCT} setup"
VIAddVersionKey FileVersion "${VERSION}"
VIAddVersionKey LegalCopyright ""

!define MUI_ICON "../src/DbBackupApp/app.ico"
!define MUI_UNICON "../src/DbBackupApp/app.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "side.bmp"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\Bakvero.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Open ${PRODUCT}"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "LICENSE.txt"
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Sets $2 to a non-empty text when the service is in this state. sc.exe does not translate the state names.
!macro InState un state
  nsExec::ExecToStack '"$SYSDIR\sc.exe" query ${SERVICE}'
  Pop $0
  Pop $2
  ${${un}StrStr} $2 "$2" "${state}"
!macroend

!macro StopEverything un
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM Bakvero.exe'
  Pop $0
  ; The name of the app in version 0.2.
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM DatabaseBackup.exe'
  Pop $0
  Delete "$SMPROGRAMS\Database Backup.lnk"
  Delete "$DESKTOP\Database Backup.lnk"
  nsExec::Exec '"$SYSDIR\sc.exe" stop ${SERVICE}'
  Pop $0
  ; Wait up to 60 seconds, so that no file is in use and a running backup can stop cleanly.
  StrCpy $1 0
  ${Do}
    !insertmacro InState "${un}" "STOP_PENDING"
    ${If} $2 == ""
      ${Break}
    ${EndIf}
    Sleep 1000
    IntOp $1 $1 + 1
  ${LoopUntil} $1 >= 60
  Sleep 1000
!macroend

!macro Need command message
  nsExec::ExecToLog '${command}'
  Pop $0
  ${If} $0 != 0
    DetailPrint "${message} (code $0)"
    SetErrorLevel 2
    MessageBox MB_ICONSTOP "${message}$\r$\nWindows error $0." /SD IDOK
    Abort
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "${PRODUCT} needs 64-bit Windows." /SD IDOK
    Abort
  ${EndIf}
  SetRegView 64
  SetShellVarContext all
FunctionEnd
Function un.onInit
  SetRegView 64
  SetShellVarContext all
FunctionEnd

Section
  !insertmacro StopEverything ""
  ${DisableX64FSRedirection}
  ; Remove files of the previous version, so none are left behind. Settings are in ProgramData and stay.
  ${If} ${FileExists} "$INSTDIR\DbBackupService.exe"
    RMDir /r "$INSTDIR"
  ${EndIf}
  SetOutPath "$INSTDIR"
  ClearErrors
  File /r "${FILES}/*"
  ${If} ${Errors}
    MessageBox MB_ICONSTOP "Some files could not be replaced. Restart Windows and run setup again." /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}

  ; The data folder holds credentials: only SYSTEM and Administrators may open it.
  CreateDirectory "$APPDATA\DbBackupService"
  !insertmacro Need '"$SYSDIR\icacls.exe" "$APPDATA\DbBackupService" /inheritance:r /grant "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"' "The data folder could not be protected."

  nsExec::Exec '"$SYSDIR\sc.exe" query ${SERVICE}'
  Pop $0
  ${If} $0 == 0
    !insertmacro Need '"$SYSDIR\sc.exe" config ${SERVICE} binPath= "\"$INSTDIR\DbBackupService.exe\"" start= auto DisplayName= "Bakvero Backup Service"' "The service could not be updated."
  ${Else}
    !insertmacro Need '"$SYSDIR\sc.exe" create ${SERVICE} binPath= "\"$INSTDIR\DbBackupService.exe\"" start= auto DisplayName= "Bakvero Backup Service"' "The service could not be installed."
  ${EndIf}
  nsExec::Exec '"$SYSDIR\sc.exe" description ${SERVICE} "Runs scheduled database and file backups."'
  Pop $0
  nsExec::Exec '"$SYSDIR\sc.exe" failure ${SERVICE} reset= 86400 actions= restart/60000/restart/300000/restart/300000'
  Pop $0
  ; A stopped service cannot report itself, so a scheduled task checks it.
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /F /TN "DbBackupService watchdog" /RU SYSTEM /SC MINUTE /MO 5 /TR "\"$INSTDIR\DbBackupService.exe\" watchdog"'
  Pop $0
  ${If} $0 != 0
    DetailPrint "The downtime check could not be scheduled (code $0). Backups still work."
  ${EndIf}

  CreateShortcut "$SMPROGRAMS\${PRODUCT}.lnk" "$INSTDIR\Bakvero.exe"
  CreateShortcut "$DESKTOP\${PRODUCT}.lnk" "$INSTDIR\Bakvero.exe"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "${UNKEY}" DisplayName "${PRODUCT}"
  WriteRegStr HKLM "${UNKEY}" DisplayVersion "${VERSION}"
  WriteRegStr HKLM "${UNKEY}" DisplayIcon "$INSTDIR\Bakvero.exe"
  WriteRegStr HKLM "${UNKEY}" InstallLocation "$INSTDIR"
  WriteRegStr HKLM "${UNKEY}" UninstallString '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNKEY}" QuietUninstallString '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNKEY}" NoModify 1
  WriteRegDWORD HKLM "${UNKEY}" NoRepair 1
  ; The first start can be slow while a virus scanner reads the new files, so wait for the state instead of trusting one attempt.
  DetailPrint "Starting the service..."
  StrCpy $1 0
  ${Do}
    IntOp $2 $1 % 20
    ${If} $2 == 0
      nsExec::Exec '"$SYSDIR\sc.exe" start ${SERVICE}'
      Pop $0
    ${EndIf}
    !insertmacro InState "" "RUNNING"
    ${If} $2 != ""
      ${Break}
    ${EndIf}
    Sleep 1000
    IntOp $1 $1 + 1
  ${LoopUntil} $1 >= 60
  ${If} $2 == ""
    SetErrorLevel 2
    MessageBox MB_ICONSTOP "The service was installed but could not start. Look in Windows Event Viewer under Application." /SD IDOK
    Abort
  ${EndIf}
SectionEnd

Section Uninstall
  !insertmacro StopEverything "Un"
  ${DisableX64FSRedirection}
  nsExec::Exec '"$SYSDIR\schtasks.exe" /Delete /F /TN "DbBackupService watchdog"'
  Pop $0
  nsExec::Exec '"$SYSDIR\sc.exe" delete ${SERVICE}'
  Pop $0
  Delete "$SMPROGRAMS\${PRODUCT}.lnk"
  Delete "$DESKTOP\${PRODUCT}.lnk"
  ${If} ${FileExists} "$INSTDIR\DbBackupService.exe"
    RMDir /r "$INSTDIR"
  ${EndIf}
  DeleteRegKey HKLM "${UNKEY}"
  ; Settings and history in ProgramData stay, because stored backups need them.
SectionEnd
