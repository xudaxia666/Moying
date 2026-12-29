Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "FileFunc.nsh"
!define APPKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Moying"
!define HOME "https://github.com/xudaxia666/Moying"
Name "墨影"
OutFile "${OUTPUT}"
!ifdef VERIFY_ONLY
  SilentInstall silent
  SilentUnInstall silent
  AutoCloseWindow true
!else
  InstallDir "$LOCALAPPDATA\Programs\Moying"
  InstallDirRegKey HKCU "${APPKEY}" "InstallLocation"
!endif
BrandingText "墨影 · 原作者 xudaxia666"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "墨影"
VIAddVersionKey "FileDescription" "墨影安装程序（Windows x64）"
VIAddVersionKey "CompanyName" "xudaxia666"
VIAddVersionKey "LegalCopyright" "Copyright © 2026 xudaxia666"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"

!define MUI_ICON "..\assets\moying.ico"
!define MUI_UNICON "..\assets\moying.ico"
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
  !ifndef VERIFY_ONLY
    ; 两个条件同时满足才进入在线更新。参数缺失时不允许误走常规静默安装。
    ${GetParameters} $0
    ${If} $0 == "/MOYINGUPDATE"
      ${If} $EXEFILE != "Moying.Update.exe"
        Abort
      ${EndIf}
      SetSilent silent
    ${ElseIf} $EXEFILE == "Moying.Update.exe"
      Abort
    ${EndIf}
  !endif
  ${Unless} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "墨影需要 64 位 Windows。" /SD IDOK
    Abort
  ${EndUnless}
  ${Unless} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "墨影需要 Windows 10 或更高版本。" /SD IDOK
    Abort
  ${EndUnless}
  ; 两个发行版本都带离线原生引擎所需的应用本地库，普通安装不写系统目录。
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
  !ifdef VERIFY_ONLY
    ; 测试版与安装版分别编译，测试位置由 NSIS 的私有临时目录决定，拒绝外部安装路径。
    InitPluginsDir
    StrCpy $INSTDIR "$PLUGINSDIR\升级验收\墨影 测试"
    !insertmacro RequireClosed
  !else
    ; 仅应用内下载副本使用这个文件名。旧进程须保持运行到新部署器完成预检。
    ${If} $EXEFILE != "Moying.Update.exe"
      !insertmacro RequireClosed
    ${EndIf}
  !endif
  SetShellVarContext current
  InitPluginsDir
  SetOutPath "$PLUGINSDIR\Moying"
  File /r "${PAYLOAD}\*"
  WriteUninstaller "$PLUGINSDIR\Moying\Uninstall-Moying.exe"
  SetOutPath "$PLUGINSDIR"
  File /oname=Moying.Deploy.exe "${DEPLOY}"
  !ifndef VERIFY_ONLY
    ${If} $EXEFILE == "Moying.Update.exe"
      ; 安装位置由已核验的暂存目录决定，不能回落到默认安装路径或创建新的卸载项。
      nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\Moying.Deploy.exe" --update "$EXEDIR"'
      Pop $0
      Pop $1
      ${If} $0 != 0
        SetErrorLevel 4
      ${EndIf}
      Return
    ${EndIf}
  !endif
  nsExec::ExecToStack /TIMEOUT=240000 '"$PLUGINSDIR\Moying.Deploy.exe" --install "$INSTDIR"'
  Pop $0
  Pop $1
  ${If} $0 != 0
    DetailPrint "$1"
    MessageBox MB_OK|MB_ICONSTOP "安装失败，原版本已保留。请检查目标目录或改用空目录。$\r$\n$1" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
  ${If} $1 != ""
    DetailPrint "上一版程序已移入独立回退目录　$1"
  ${EndIf}
  !ifdef VERIFY_ONLY
    IfFileExists "$INSTDIR\Moying.exe" 0 failed
    IfFileExists "$INSTDIR\Moying.Recorder.exe" 0 failed
    IfFileExists "$INSTDIR\native\tesseract50.dll" 0 failed
    IfFileExists "$INSTDIR\config.ini" 0 failed
    FileOpen $2 "$INSTDIR\个人文件.txt" w
    FileWrite $2 "keep"
    FileClose $2
    ExecWait '"$INSTDIR\Uninstall-Moying.exe" /S _?=$INSTDIR' $0
    ${If} $0 != 0
      Goto failed
    ${EndIf}
    IfFileExists "$INSTDIR\Moying.exe" failed
    IfFileExists "$INSTDIR\Moying.files.json" failed
    IfFileExists "$INSTDIR\native\bergamot.dll" failed
    IfFileExists "$INSTDIR\个人文件.txt" 0 failed
    IfFileExists "$INSTDIR\config.ini" verified failed
    failed:
      SetErrorLevel 9
      Abort
    verified:
    SetErrorLevel 0
  !else
  SetOutPath "$INSTDIR"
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
  !endif
SectionEnd

Section "Uninstall"
  !insertmacro RequireClosed
  !ifdef VERIFY_ONLY
    IfFileExists "$INSTDIR\个人文件.txt" +3
      SetErrorLevel 8
      Abort
  !else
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
  !endif
  !include "${DELETE_LIST}"
  Delete "$INSTDIR\Uninstall-Moying.exe"
  RMDir "$INSTDIR"
SectionEnd
