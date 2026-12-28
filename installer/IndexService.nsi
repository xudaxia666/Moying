Unicode true
RequestExecutionLevel admin
!include "x64.nsh"
!include "LogicLib.nsh"
!define SERVICEKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\MoyingIndex"
Name "墨影 NTFS 快速索引"
OutFile "${OUTPUT}"
SetCompressor /SOLID lzma
SilentInstall silent
ShowUninstDetails show
Var Slot
Var OldSlot
Var Guard
VIProductVersion "${VERSION}.0"
VIAddVersionKey "FileDescription" "墨影 NTFS 快速索引安装程序"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductName" "墨影 NTFS 快速索引"
VIAddVersionKey "LegalCopyright" "Copyright © 2026 xudaxia666"

!macro InitIndex
  SetRegView 64
  ; 系统组件只能安装在预定的受保护目录，不能接受 /D 指定的用户可写位置。
  StrCpy $INSTDIR "$PROGRAMFILES64\MoyingIndex"
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Global\MoyingIndexSetup-v1") p .r0 ?e'
  Pop $1
  StrCpy $Guard $0
  ${If} $1 == 183
  ${OrIf} $Guard == 0
    SetErrorLevel 2
    Abort
  ${EndIf}
  ReadRegStr $OldSlot HKLM "${SERVICEKEY}" "Slot"
!macroend

Function .onInit
  !insertmacro InitIndex
FunctionEnd
Function un.onInit
  !insertmacro InitIndex
FunctionEnd

; 仅删除打包清单中存在的文件，不递归清空目录。
!macro ClearSlot
  !include "${DELETE_LIST}"
  RMDir "$INSTDIR\$Slot"
!macroend

Section
  StrCpy $Slot "A"
  ${If} $OldSlot == "A"
    StrCpy $Slot "B"
  ${EndIf}
  SetOutPath "$INSTDIR\$Slot"
  File /r "${SERVICE}\*"
  nsExec::ExecToLog /TIMEOUT=90000 '"$INSTDIR\$Slot\Moying.IndexService.exe" --install'
  Pop $0
  ${If} $0 != 0
    SetErrorLevel 3
    Abort
  ${EndIf}
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall-Index.exe"
  WriteRegStr HKLM "${SERVICEKEY}" "DisplayName" "墨影 NTFS 快速索引"
  WriteRegStr HKLM "${SERVICEKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${SERVICEKEY}" "UninstallString" '"$INSTDIR\Uninstall-Index.exe"'
  WriteRegStr HKLM "${SERVICEKEY}" "Slot" "$Slot"
  WriteRegDWORD HKLM "${SERVICEKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${SERVICEKEY}" "NoRepair" 1
  ; 只有新服务已启动、协议验证成功后才回收上一版。
  ${If} $OldSlot == "A"
  ${OrIf} $OldSlot == "B"
    StrCpy $Slot $OldSlot
    !insertmacro ClearSlot
  ${EndIf}
SectionEnd

Section "Uninstall"
  ${If} $OldSlot != "A"
  ${AndIf} $OldSlot != "B"
    SetErrorLevel 2
    Abort
  ${EndIf}
  MessageBox MB_YESNO|MB_DEFBUTTON2 "卸载会关闭此电脑上所有用户的墨影 NTFS 加速，普通搜索仍可使用。确认卸载吗？" /SD IDNO IDYES remove
    SetErrorLevel 2
    Abort
  remove:
  nsExec::ExecToLog /TIMEOUT=90000 '"$INSTDIR\$OldSlot\Moying.IndexService.exe" --remove'
  Pop $0
  ${If} $0 != 0
    MessageBox MB_OK "服务尚未移除。请稍后在已安装的应用中重试卸载。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
  StrCpy $Slot "A"
  !insertmacro ClearSlot
  StrCpy $Slot "B"
  !insertmacro ClearSlot
  DeleteRegKey HKLM "${SERVICEKEY}"
  Delete "$INSTDIR\Uninstall-Index.exe"
  RMDir "$INSTDIR"
SectionEnd
