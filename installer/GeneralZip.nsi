; =============================================================================
;  GeneralZip for Windows — 安装包脚本（NSIS 3.x + Modern UI 2）
;
;  由 installer\make-installer.ps1 调用 makensis 编译；也可手动编译（与工作目录无关）：
;      makensis /DAPPVERSION=2.0.0 GeneralZip.nsi
;
;  命令行 define：
;      APPVERSION      展示版本号（必填），如 2.0.0 或 2.0.0-beta.1
;      APPFILEVERSION  文件版本资源（X.X.X.X），默认取 APPVERSION 的前三段 + ".0"
;      OUTFILE         输出文件，默认 output\GeneralZip-Setup-<APPVERSION>.exe
;      SRCDIR          Shell 的 publish 目录，默认本目录下的 publish
;      ESTSIZEKB       安装文件总大小（KB），写入“程序和功能”的 EstimatedSize；0 = 不写
;
;  本文件含中文字符串，必须保持 UTF-8 BOM（无 BOM 时 makensis 按 ANSI 代码页读取会乱码）。
; =============================================================================

Unicode true

!include "MUI2.nsh"
!include "x64.nsh"
!include "WinVer.nsh"

; ------------------------------------------------------------------ 参数 ----
!ifndef APPVERSION
  !error "APPVERSION is not defined. Build via installer\make-installer.ps1, or pass /DAPPVERSION=x.y.z"
!endif
!ifndef APPFILEVERSION
  ; 文件版本取前三段补 ".0"；预发布 / 构建元数据后缀（2.0.0-beta.1+abc）不进入 X.X.X.X
  !searchparse /noerrors "${APPVERSION}" "" GZ_VF1 "." GZ_VF2 "." GZ_VF3
  !searchparse /noerrors "${GZ_VF3}" "" GZ_VF3 "-" GZ_VFPRE
  !searchparse /noerrors "${GZ_VF3}" "" GZ_VF3 "+" GZ_VFBUILD
  !define APPFILEVERSION "${GZ_VF1}.${GZ_VF2}.${GZ_VF3}.0"
!endif
!ifndef SRCDIR
  !define SRCDIR "${__FILEDIR__}\publish"
!endif
!ifndef OUTFILE
  !define OUTFILE "${__FILEDIR__}\output\GeneralZip-Setup-${APPVERSION}.exe"
!endif
!ifndef ESTSIZEKB
  !define ESTSIZEKB 0
!endif

!define APPNAME "GeneralZip"
!define APPEXE "GeneralZip.Shell.exe"
!define APPCOMPANY "GeneralLibrary"
!define APPURL "https://github.com/GeneralLibrary/GeneralZip"
!define APPCOPYRIGHT "Copyright (c) 2026 GeneralZip Contributors"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\GeneralZip"
; 与 7-Zip 同构的 COM 右键菜单扩展（native/generalzip-shellext）
!define GZ_CLSID "{7D4E2A61-3C58-4B9F-A2E1-6F8D1C5B0E93}"
!define GZ_SHELLEXT "generalzip_shellext.dll"
!define GZ_ICON "${__FILEDIR__}\..\docs\GeneralZip.ico"

; ------------------------------------------------------------ 安装器属性 ----
Name "${APPNAME} ${APPVERSION}"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\${APPNAME}"
; 覆盖安装沿用上次的安装目录（首次安装读不到，退回 InstallDir）
InstallDirRegKey HKLM "${UNINSTKEY}" "InstallLocation"
; 右键菜单要写 HKLM 的 COM 注册，必须全机安装
RequestExecutionLevel admin
; 发行包不追求实时进度：固实 LZMA 换最小体积
SetCompressor /SOLID lzma
SetCompressorDictSize 16
CRCCheck on
ManifestDPIAware true
BrandingText "${APPNAME}"

; exe 属性页「详细信息」里的版本信息
VIProductVersion "${APPFILEVERSION}"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "CompanyName" "${APPCOMPANY}"
VIAddVersionKey "LegalCopyright" "${APPCOPYRIGHT}"
VIAddVersionKey "FileDescription" "${APPNAME} Setup"
VIAddVersionKey "FileVersion" "${APPVERSION}"
VIAddVersionKey "ProductVersion" "${APPVERSION}"

; ------------------------------------------------------------ Modern UI ----
!define MUI_ICON "${GZ_ICON}"
!define MUI_UNICON "${GZ_ICON}"
!define MUI_ABORTWARNING
; 完成页左下角的项目主页链接（文字见 GZ_FinishLink）
!define MUI_FINISHPAGE_LINK "$(GZ_FinishLink)"
!define MUI_FINISHPAGE_LINK_LOCATION "${APPURL}"

; 欢迎 → 许可证 → 安装目录 → 安装 → 完成；卸载：确认 → 卸载
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "$(GZ_License)"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

; ------------------------------------------------------------------ 语言 ----
; NSIS 按 Windows 显示语言选择安装语言；显示语言不在列表里时用第一种（英文兜底）。
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

; 许可协议随安装语言切换：英文 / 简体中文各一份（纯文本须带 UTF-8 BOM，否则中文乱码）
LicenseLangString GZ_License ${LANG_ENGLISH} "${__FILEDIR__}\license\GeneralZip-License.en-US.txt"
LicenseLangString GZ_License ${LANG_SIMPCHINESE} "${__FILEDIR__}\license\GeneralZip-License.zh-CN.txt"

LangString GZ_MsgX64 ${LANG_ENGLISH} "${APPNAME} requires a 64-bit edition of Windows."
LangString GZ_MsgX64 ${LANG_SIMPCHINESE} "${APPNAME} 需要 64 位版本的 Windows。"
LangString GZ_MsgWin10 ${LANG_ENGLISH} "${APPNAME} requires Windows 10 or later."
LangString GZ_MsgWin10 ${LANG_SIMPCHINESE} "${APPNAME} 需要 Windows 10 或更高版本。"
LangString GZ_MsgCloseRunning ${LANG_ENGLISH} "${APPNAME} is running. Click OK to close it and continue."
LangString GZ_MsgCloseRunning ${LANG_SIMPCHINESE} "${APPNAME} 正在运行。单击“确定”关闭它并继续。"
LangString GZ_FinishLink ${LANG_ENGLISH} "GeneralZip project page"
LangString GZ_FinishLink ${LANG_SIMPCHINESE} "GeneralZip 项目主页"

LangString un.GZ_MsgCloseRunning ${LANG_ENGLISH} "${APPNAME} is running. Click OK to close it and continue."
LangString un.GZ_MsgCloseRunning ${LANG_SIMPCHINESE} "${APPNAME} 正在运行。单击“确定”关闭它并继续。"

; -------------------------------------------------------------- 公共函数 ----
; 安装器与卸载器各插入一份（UN 为 "" 或 "un."，IDX 用于区分标号）。
; 初始化函数名：安装器必须是 ".onInit"，卸载器是 "un.onInit"（UN 已含点，不能再补）。
!macro GZ_COMMON_FUNCTIONS UN IDX

  !if "${UN}" == ""
    Function .onInit
  !else
    Function ${UN}onInit
  !endif
    ; NSIS 已按 Windows 显示语言选好安装语言。繁体中文等其它中文变体没有单独翻译，
    ; 统一回退到简体中文。
    System::Call 'kernel32::GetUserDefaultUILanguage() i .r0'
    IntOp $0 $0 & 0x3FF
    ${If} $0 == 4
      StrCpy $LANGUAGE ${LANG_SIMPCHINESE}
    ${EndIf}

    !if "${UN}" == ""
    ; 系统要求：64 位 Windows 10 及以上（Shell 是 x64 的自包含 .NET 8 程序）
    ${IfNot} ${RunningX64}
      MessageBox MB_OK|MB_ICONSTOP "$(GZ_MsgX64)" /SD IDOK
      Abort
    ${EndIf}
    ${IfNot} ${AtLeastWin10}
      MessageBox MB_OK|MB_ICONSTOP "$(GZ_MsgWin10)" /SD IDOK
      Abort
    ${EndIf}
    !endif
  FunctionEnd

  ; ${APPEXE} 是否在运行 → $R9（1 = 在运行）。
  ; tasklist 无论是否匹配都返回 0，只能看输出：/FO CSV /NH 时匹配行以 "GeneralZip.Shell.exe
  ; 开头，不匹配时是本地化的“没有运行的任务”提示（不以引号开头），与系统语言无关。
  Function ${UN}GZIsAppRunning
    StrCpy $R9 0
    nsExec::ExecToStack '"$SYSDIR\tasklist.exe" /FI "IMAGENAME eq ${APPEXE}" /FO CSV /NH'
    Pop $R7
    Pop $R8
    StrLen $R6 "${APPEXE}"
    IntOp $R6 $R6 + 1
    StrCpy $R7 $R8 $R6
    ${If} $R7 == '"${APPEXE}'
      StrCpy $R9 1
    ${EndIf}
  FunctionEnd

  ; 关闭正在运行的 ${APPEXE}：先请求正常退出（最多等 5 秒）；仍在运行时静默安装直接结束
  ; 进程，交互安装征求用户同意，不同意则中止。
  Function ${UN}GZCloseRunningApp
    Call ${UN}GZIsAppRunning
    ${If} $R9 == 0
      Return
    ${EndIf}
    nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /IM ${APPEXE}'
    Pop $R9
    StrCpy $R8 0
    gz_close_wait_${IDX}:
      Sleep 500
      IntOp $R8 $R8 + 1
      Call ${UN}GZIsAppRunning
      ${If} $R9 == 0
        Return
      ${EndIf}
      ${If} $R8 < 10
        Goto gz_close_wait_${IDX}
      ${EndIf}
    IfSilent gz_close_force_${IDX}
      MessageBox MB_OKCANCEL|MB_ICONEXCLAMATION "$(${UN}GZ_MsgCloseRunning)" /SD IDOK IDOK gz_close_force_${IDX}
      Abort
    gz_close_force_${IDX}:
    nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ${APPEXE}'
    Pop $R9
    Sleep 500
  FunctionEnd

!macroend

!insertmacro GZ_COMMON_FUNCTIONS "" "1"
!insertmacro GZ_COMMON_FUNCTIONS "un." "2"

; ------------------------------------------------------------------ 安装 ----
Section "GeneralZip" SecGeneralZip
  SetRegView 64
  SetOutPath "$INSTDIR"

  ; 正在运行的 Shell（压缩 / 解压 / 浏览窗口）会占用 exe，先正常关闭
  Call GZCloseRunningApp

  ; ---- 右键菜单扩展 DLL ----
  ; Explorer 一旦构建过右键菜单就会常驻映射 generalzip_shellext.dll（DllCanUnloadNow 恒 S_FALSE，与 7-Zip 一致），
  ; 此时直接覆盖会弹「无法写入」。已加载的 DLL 允许改名：先把旧文件挪成 generalzip_shellext.N.old，
  ; 新文件落在原名上（注册表路径不变）；.old 由本段末尾 / 卸载清理，仍被映射的留给下次（无害）。
  StrCpy $R9 "0"
  gz_bi_loop:
    ClearErrors
    FileOpen $0 "$INSTDIR\${GZ_SHELLEXT}" "a"
    IfErrors gz_bi_locked
    FileClose $0
    Goto gz_bi_done
  gz_bi_locked:
    IntOp $R9 $R9 + 1
    IntCmp $R9 20 gz_bi_done 0 gz_bi_done
    Delete "$INSTDIR\generalzip_shellext.$R9.old"
    Rename "$INSTDIR\${GZ_SHELLEXT}" "$INSTDIR\generalzip_shellext.$R9.old"
    IfFileExists "$INSTDIR\${GZ_SHELLEXT}" gz_bi_loop 0
    DetailPrint "${APPNAME}: shell extension DLL in use, old copy moved to generalzip_shellext.$R9.old"
  gz_bi_done:

  ; ---- 程序文件（Shell 自包含单文件 + 原生核心 + 右键菜单扩展 + Avalonia 原生依赖）----
  SetOutPath "$INSTDIR"
  File "${SRCDIR}\GeneralZip.Shell.exe"
  File "${SRCDIR}\generalzip_native.dll"
  File "${SRCDIR}\${GZ_SHELLEXT}"
  File "${SRCDIR}\libHarfBuzzSharp.dll"
  File "${SRCDIR}\libSkiaSharp.dll"
  File "${SRCDIR}\av_libglesv2.dll"
  SetOutPath "$INSTDIR\license"
  File "${__FILEDIR__}\license\GeneralZip-License.en-US.txt"
  File "${__FILEDIR__}\license\GeneralZip-License.zh-CN.txt"
  SetOutPath "$INSTDIR"

  ; ---- 注册 COM 右键菜单扩展（与 7-Zip 同构）----
  ; 与 7-Zip 的安装器一样直接写键：安装器是 32 位进程，RegDLL 加载不了 x64 的 generalzip_shellext.dll（静默失败）。
  ; 键结构与 7-Zip 逐键同构；DLL 自带的 DllRegisterServer 保留给 regsvr32 手工注册 / 注销。
  WriteRegStr HKLM "SOFTWARE\Classes\CLSID\${GZ_CLSID}" "" "${APPNAME} Shell Extension"
  WriteRegStr HKLM "SOFTWARE\Classes\CLSID\${GZ_CLSID}\InprocServer32" "" "$INSTDIR\${GZ_SHELLEXT}"
  WriteRegStr HKLM "SOFTWARE\Classes\CLSID\${GZ_CLSID}\InprocServer32" "ThreadingModel" "Apartment"
  WriteRegStr HKLM "SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved" "${GZ_CLSID}" "${APPNAME} Shell Extension"
  WriteRegStr HKLM "SOFTWARE\Classes\*\shellex\ContextMenuHandlers\${APPNAME}" "" "${GZ_CLSID}"
  WriteRegStr HKLM "SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\${APPNAME}" "" "${GZ_CLSID}"
  WriteRegStr HKLM "SOFTWARE\Classes\Folder\shellex\ContextMenuHandlers\${APPNAME}" "" "${GZ_CLSID}"
  ; 子菜单由 DLL 在 Explorer 进程内按选中项类型运行时生成；SHCNE_ASSOCCHANGED 让 Explorer 重新枚举 handler
  System::Call 'shell32::SHChangeNotify(i 134217728, i 0, p 0, p 0)'
  ; 历次覆盖安装挪开的旧 DLL：已随 Explorer 退出解除映射的在此删除，仍被映射的留给下次
  StrCpy $R9 "0"
  gz_ai_loop:
    IntOp $R9 $R9 + 1
    IntCmp $R9 20 gz_ai_done 0 gz_ai_done
    Delete "$INSTDIR\generalzip_shellext.$R9.old"
    Goto gz_ai_loop
  gz_ai_done:

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; ---- “程序和功能”条目 ----
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${APPNAME} ${APPVERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${APPVERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${APPCOMPANY}"
  ; InstallLocation 供覆盖安装沿用目录（InstallDirRegKey）与控制面板“安装位置”使用
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${APPEXE},0"
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKLM "${UNINSTKEY}" "URLInfoAbout" "${APPURL}"
  WriteRegStr HKLM "${UNINSTKEY}" "HelpLink" "${APPURL}"
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
  !if ${ESTSIZEKB} > 0
  WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" ${ESTSIZEKB}
  !endif
  ; 安装日期（Unix epoch，REG_DWORD，第三方卸载工具可读）只在首次安装时写入，覆盖安装保留原始日期
  ClearErrors
  ReadRegDWORD $0 HKLM "${UNINSTKEY}" "InstallDate"
  ${If} ${Errors}
    System::Call 'kernel32::GetSystemTimeAsFileTime(*l.r0)'
    System::Int64Op $0 / 10000000
    Pop $0
    System::Int64Op $0 - 11644473600
    Pop $0
    WriteRegDWORD HKLM "${UNINSTKEY}" "InstallDate" $0
  ${EndIf}
SectionEnd

; ------------------------------------------------------------------ 卸载 ----
Section "Uninstall"
  SetRegView 64

  ; ---- 注销 COM 右键菜单扩展（与 7-Zip 同构）----
  ; 与注册时对称地直接删键（安装器是 32 位进程，UnRegDLL 加载不了 x64 DLL，不用它）
  DeleteRegValue HKLM "SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved" "${GZ_CLSID}"
  DeleteRegKey HKLM "SOFTWARE\Classes\*\shellex\ContextMenuHandlers\${APPNAME}"
  DeleteRegKey HKLM "SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\${APPNAME}"
  DeleteRegKey HKLM "SOFTWARE\Classes\Folder\shellex\ContextMenuHandlers\${APPNAME}"
  DeleteRegKey HKLM "SOFTWARE\Classes\CLSID\${GZ_CLSID}"
  System::Call 'shell32::SHChangeNotify(i 134217728, i 0, p 0, p 0)'

  ; 关闭正在运行的 Shell（压缩 / 解压 / 浏览窗口），否则 exe 被占用删不掉
  Call un.GZCloseRunningApp

  ; Explorer 仍映射着 DLL 时 Delete 会失败：改名挪到 %TEMP%（同卷 rename 对已映射的 DLL 允许），跨卷则 /REBOOTOK 兜底
  Delete "$INSTDIR\${GZ_SHELLEXT}"
  IfFileExists "$INSTDIR\${GZ_SHELLEXT}" 0 gz_un_old
    Delete "$TEMP\generalzip_shellext.uninst.old"
    Rename "$INSTDIR\${GZ_SHELLEXT}" "$TEMP\generalzip_shellext.uninst.old"
    IfFileExists "$INSTDIR\${GZ_SHELLEXT}" 0 gz_un_old
    Delete /REBOOTOK "$INSTDIR\${GZ_SHELLEXT}"
  gz_un_old:
  ; 历次覆盖安装挪开的 .old（未被映射的直接删掉，仍被映射的重启后删）
  StrCpy $R9 "0"
  gz_un_loop:
    IntOp $R9 $R9 + 1
    IntCmp $R9 20 gz_un_done 0 gz_un_done
    Delete /REBOOTOK "$INSTDIR\generalzip_shellext.$R9.old"
    Goto gz_un_loop
  gz_un_done:

  ; ---- 程序文件（只删安装器落下的文件，不用 RMDir /r，避免误删用户放进来的数据）----
  Delete "$INSTDIR\license\GeneralZip-License.en-US.txt"
  Delete "$INSTDIR\license\GeneralZip-License.zh-CN.txt"
  RMDir "$INSTDIR\license"
  Delete "$INSTDIR\av_libglesv2.dll"
  Delete "$INSTDIR\libHarfBuzzSharp.dll"
  Delete "$INSTDIR\libSkiaSharp.dll"
  Delete "$INSTDIR\generalzip_native.dll"
  Delete "$INSTDIR\${GZ_SHELLEXT}"
  Delete "$INSTDIR\${APPEXE}"
  ; Shell 崩溃时写在程序目录的日志
  Delete "$INSTDIR\shell-crash.log"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  ; 早期安装包（GeneralPack 制作）释放到 %TEMP% 的快捷方式图标
  Delete "$TEMP\gpack-shortcut-icon.ico"

  ; “程序和功能”条目
  DeleteRegKey HKLM "${UNINSTKEY}"
SectionEnd
