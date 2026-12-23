; Local x64 package. The old electron-builder install can contain user data in
; resources\backend\data. Never uninstall it or use its path as a destination.
Unicode true
RequestExecutionLevel user
AllowSkipFiles off
ManifestDPIAware true
SetCompressor /SOLID lzma
SetCompressorDictSize 32
CRCCheck force
!include "LogicLib.nsh"
!include "x64.nsh"
!include "MUI2.nsh"

!define PRODUCT "DBI.CommLab"
!define VERSION "2.0.0"
!define FOLDER "$LOCALAPPDATA\Programs\DBI.CommLab\2.0.0"
!define OLDKEY "Software\1535fb21-7399-59cf-bd9d-c271d8a03581"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\DBI.CommLab.Native"
!define SHORTCUT "$SMPROGRAMS\DBI.CommLab 2.0.lnk"
!define MUI_ICON "DBI.ico"
!define MUI_UNICON "DBI.ico"
Name "DBI.CommLab 2.0.0 (x64)"
OutFile "DBI.CommLab-Setup-2.0.0-win-x64.exe"
VIProductVersion "2.0.0.0"
VIAddVersionKey /LANG=1033 "ProductName" "DBI.CommLab"
VIAddVersionKey /LANG=1033 "ProductVersion" "2.0.0"
VIAddVersionKey /LANG=1033 "FileVersion" "2.0.0"
VIAddVersionKey /LANG=1033 "FileDescription" "DBI.CommLab · Windows x64 setup"
VIAddVersionKey /LANG=1033 "LegalCopyright" "DBI"
!define MUI_WELCOMEPAGE_TITLE "DBI.CommLab 2.0 for Windows"
!define MUI_WELCOMEPAGE_TEXT "Install for the current user. CommLab starts offline.$\r$\n$\r$\nCommTest 1.x stays in place. Before migrating, back up both its closed Chromium profile and backend SQLite directory. Use File > Import CommTest in CommLab with the verified export."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TEXT "Setup finished. Open DBI.CommLab from the Start menu. Import CommTest data separately from a verified export."
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Var Stage
Var OwnerLock
Var Legacy

!macro Prepare
    SetShellVarContext current
    SetRegView 64
    ${Unless} ${IsNativeAMD64}
        MessageBox MB_ICONSTOP "This package requires Windows x64." /SD IDOK
        SetErrorLevel 10
        Abort
    ${EndUnless}
    System::Call 'kernel32::CreateMutexW(p0,i0,w "Local\DBI.CommLab.Native.Setup")p.s ?e'
    Pop $0
    Pop $OwnerLock
    ${If} $OwnerLock == 0
    ${OrIf} $0 = 183
        MessageBox MB_ICONSTOP "Another setup is running." /SD IDOK
        SetErrorLevel 11
        Abort
    ${EndIf}
!macroend

; Do not follow directory links during installation or uninstallation.
!macro RejectLink dir
    System::Call 'kernel32::GetFileAttributesW(w "${dir}")i.r0'
    ${If} $0 != -1
        IntOp $1 $0 & 0x400
        ${If} $1 != 0
            MessageBox MB_ICONSTOP "A linked directory was found in the program path. Setup stopped." /SD IDOK
            SetErrorLevel 12
            Abort
        ${EndIf}
    ${EndIf}
!macroend

!macro CheckFolders
    !insertmacro RejectLink "$LOCALAPPDATA\Programs"
    !insertmacro RejectLink "$LOCALAPPDATA\Programs\DBI.CommLab"
    !insertmacro RejectLink "$INSTDIR"
    !include "subdirs.nsh"
!macroend

Function .onInit
    !insertmacro Prepare
    StrCpy $INSTDIR "${FOLDER}"
    !insertmacro CheckFolders
    ReadRegStr $Legacy HKCU "${OLDKEY}" "InstallLocation"
    StrCmp $Legacy "" 0 found
    ReadRegStr $Legacy HKLM "${OLDKEY}" "InstallLocation"
    StrCmp $Legacy "" done
found:
    MessageBox MB_ICONINFORMATION "CommTest 1.x detected. Back up the closed application data before importing. This setup leaves the original installation and database intact." /SD IDOK
done:
FunctionEnd

Section "DBI.CommLab"
    ; /D cannot redirect writes to a legacy application or another tree.
    StrCpy $INSTDIR "${FOLDER}"
    !insertmacro CheckFolders
    ReadRegStr $0 HKCU "${KEY}" "InstallLocation"
    StrCmp $0 "" fresh
    StrCmp $0 "$INSTDIR" check conflict
fresh:
    IfFileExists "${SHORTCUT}" conflict
check:
    IfFileExists "$INSTDIR\*.*" existing
    ClearErrors
    CreateDirectory "$LOCALAPPDATA\Programs\DBI.CommLab"
    IfErrors failed
    GetTempFileName $Stage "$LOCALAPPDATA\Programs\DBI.CommLab"
    IfErrors failed
    Delete "$Stage"
    IfErrors failed
    System::Call 'kernel32::CreateDirectoryW(w "$Stage",p0)i.r0'
    StrCmp $0 0 failed
    ClearErrors
    SetOutPath "$Stage"
    IfErrors failed
    File /r "payload\*"
    IfErrors failed
    WriteUninstaller "$Stage\Uninstall.exe"
    IfErrors failed
    FileOpen $0 "$Stage\build.id" w
    IfErrors failed
    FileWrite $0 "${BUILD_ID}"
    FileClose $0
    IfErrors failed
    SetOutPath "$LOCALAPPDATA\Programs\DBI.CommLab"
    Rename "$Stage" "$INSTDIR"
    IfErrors failed
    Goto register
existing:
    ClearErrors
    FileOpen $0 "$INSTDIR\build.id" r
    IfErrors conflict
    FileRead $0 $1
    FileClose $0
    StrCmp $1 "${BUILD_ID}" 0 conflict
    IfFileExists "$INSTDIR\Uninstall.exe" 0 conflict
    !include "present.nsh"
register:
    ClearErrors
    SetOutPath "$INSTDIR"
    WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${KEY}" "DisplayName" "DBI.CommLab 2.0 (x64)"
    WriteRegStr HKCU "${KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\DBI.CommLab.exe"
    WriteRegStr HKCU "${KEY}" "Publisher" "DBI"
    WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKCU "${KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
    WriteRegDWORD HKCU "${KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
    IfErrors failed
    CreateShortcut "${SHORTCUT}" "$INSTDIR\DBI.CommLab.exe"
    IfErrors failed
    SetErrorLevel 0
    Goto done
conflict:
    MessageBox MB_ICONSTOP "A different or incomplete build already occupies this location. Preserve it and check the installed version first." /SD IDOK
    SetErrorLevel 13
    Abort
failed:
    MessageBox MB_ICONSTOP "Setup could not finish. Verify permissions and disk space, then run this same build again. Preserve any staging folder for inspection." /SD IDOK
    SetErrorLevel 14
    Abort
done:
SectionEnd

Function un.onInit
    !insertmacro Prepare
    StrCmp $INSTDIR "${FOLDER}" 0 mismatch
    !insertmacro CheckFolders
    ReadRegStr $0 HKCU "${KEY}" "InstallLocation"
    StrCmp $0 "$INSTDIR" 0 mismatch
    ClearErrors
    FileOpen $0 "$INSTDIR\build.id" r
    IfErrors mismatch
    FileRead $0 $1
    FileClose $0
    StrCmp $1 "${BUILD_ID}" ok
mismatch:
    MessageBox MB_ICONSTOP "The installed build or location could not be verified." /SD IDOK
    SetErrorLevel 15
    Abort
ok:
FunctionEnd

Section "Uninstall"
    IfFileExists "$INSTDIR\DBI.CommLab.exe" 0 remove
    System::Call 'kernel32::CreateFileW(w "$INSTDIR\DBI.CommLab.exe",i 0x40000000,i 0,p0,i 3,i 0,p0)p.r0'
    IntPtrCmp $0 -1 blocked
    System::Call 'kernel32::CloseHandle(p r0)'
remove:
    ; Generated only from the verified publish list. No recursive directory deletion.
    SetOutPath "$TEMP"
    !include "owned.nsh"
    ClearErrors
    Delete "${SHORTCUT}"
    IfErrors blocked
    DeleteRegKey HKCU "${KEY}"
    IfErrors blocked
    Delete "$INSTDIR\build.id"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
    RMDir "$LOCALAPPDATA\Programs\DBI.CommLab"
    SetErrorLevel 0
    Goto done
blocked:
    MessageBox MB_ICONSTOP "Close DBI.CommLab and check permissions before retrying removal. Workspace data is kept separately." /SD IDOK
    SetErrorLevel 16
    Abort
done:
SectionEnd
