Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!define APPKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Moying"
!define HOME "https://github.com/xudaxia666/Moying"
Name "墨影"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\Moying"
InstallDirRegKey HKCU "${APPKEY}" "InstallLocation"
BrandingText "墨影 · 原作者 xudaxia666"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "墨影"
VIAddVersionKey "FileDescription" "墨影安装程序（Windows x64）"
VIAddVersionKey "CompanyName" "xudaxia666"
VIAddVersionKey "LegalCopyright" "Copyright © 2026 xudaxia666"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"

!define MUI_ICON "..\NTLauncher\Resources\NTLauncher.ico"
!define MUI_UNICON "..\NTLauncher\Resources\NTLauncher.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "安装墨影 ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "截图、标注、长截图、文字识别、翻译、录屏与文件搜索。$\r$\n$\r$\n墨影会安装到当前用户的目录。更新前，请先在托盘退出正在运行的墨影。已有配置和翻译模型将保留。首次搜索时才建立索引，快速索引服务可另行启用。$\r$\n$\r$\n原作者 xudaxia666"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\Moying.exe"
!define MUI_FINISHPAGE_RUN_TEXT "启动墨影"
!define MUI_FINISHPAGE_LINK "查看源代码和使用说明"
!define MUI_FINISHPAGE_LINK_LOCATION "${HOME}"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function .onInit
  ${Unless} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "墨影需要 64 位 Windows。" /SD IDOK
    Abort
  ${EndUnless}
  ${Unless} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "墨影需要 Windows 10 或更高版本。" /SD IDOK
    Abort
  ${EndUnless}
  ; 录制组件依赖系统的 x64 VC++ 运行库。仅引导到微软官方页面，不静默提权或修改系统。
  ${DisableX64FSRedirection}
  IfFileExists "$SYSDIR\msvcp140.dll" 0 missing
  IfFileExists "$SYSDIR\vcruntime140.dll" 0 missing
  IfFileExists "$SYSDIR\vcruntime140_1.dll" 0 missing
  IfFileExists "$SYSDIR\concrt140.dll" ready missing
  missing:
    ${EnableX64FSRedirection}
    MessageBox MB_YESNO|MB_ICONEXCLAMATION "缺少 Microsoft Visual C++ x64 运行库。是否打开微软官方下载链接？安装运行库后请重新运行本安装包。" /SD IDNO IDNO end
    ExecShell "open" "https://aka.ms/vs/17/release/vc_redist.x64.exe"
    end:
    Abort
  ready:
    ${EnableX64FSRedirection}
FunctionEnd

!macro RequireClosed
  ; 按安装路径检查文件占用，不结束其他目录的实例，也不打断未保存的录制。
  IfFileExists "$INSTDIR\Moying.exe" 0 available
  System::Call 'kernel32::CreateFileW(w "$INSTDIR\Moying.exe", i 0x40000000, i 0, p 0, i 3, i 0, p 0) p.r0'
  ${If} $0 == -1
    MessageBox MB_OK|MB_ICONSTOP "无法更新此目录中的墨影。请先从托盘退出墨影，并检查目录写入权限。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
  available:
!macroend

Section "墨影"
  !insertmacro RequireClosed
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  File /r /x config.ini "${PAYLOAD}\*"
  SetOutPath "$INSTDIR"
  ; 用户配置由程序维护，升级时即使配置比模板更旧也不能覆盖。
  SetOverwrite off
  File "${PAYLOAD}\config.ini"
  SetOverwrite on
  WriteUninstaller "$INSTDIR\Uninstall-Moying.exe"
  CreateShortcut "$SMPROGRAMS\墨影.lnk" "$INSTDIR\Moying.exe"
  WriteRegStr HKCU "${APPKEY}" "DisplayName" "墨影"
  WriteRegStr HKCU "${APPKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${APPKEY}" "Publisher" "xudaxia666"
  WriteRegStr HKCU "${APPKEY}" "URLInfoAbout" "${HOME}"
  WriteRegStr HKCU "${APPKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${APPKEY}" "DisplayIcon" "$INSTDIR\Moying.exe"
  WriteRegStr HKCU "${APPKEY}" "UninstallString" '"$INSTDIR\Uninstall-Moying.exe"'
  WriteRegDWORD HKCU "${APPKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${APPKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  !insertmacro RequireClosed
  SetShellVarContext current
  ; 加速服务独立注册，不在卸载当前用户主程序时删除其他用户依赖的组件。
  SetRegView 64
  ReadRegStr $1 HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\MoyingIndex" "Slot"
  SetRegView 32
  ${If} $1 != ""
    MessageBox MB_OK "本机的墨影 NTFS 快速索引服务将保留。如已无人使用，可在 Windows 已安装的应用中单独卸载。" /SD IDOK
  ${EndIf}
  ; 仅清除本副本登记的启动命令，保留其它路径的启动项、用户配置、录制文件和模型。
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "墨影"
  ${If} $0 == '"$INSTDIR\Moying.exe" --tray'
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "墨影"
  ${EndIf}
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 == "$INSTDIR"
    Delete "$SMPROGRAMS\墨影.lnk"
    DeleteRegKey HKCU "${APPKEY}"
  ${EndIf}
  !include "${DELETE_LIST}"
  Delete "$INSTDIR\Uninstall-Moying.exe"
  RMDir "$INSTDIR"
SectionEnd
