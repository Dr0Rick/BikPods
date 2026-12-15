#ifndef AppVersion
  #error AppVersion is not defined: build with build.ps1
#endif
#define UsbipSetup "USBip-0.9.8.1-x64.exe"

[Setup]
AppId={{6F2D7C1E-93B4-4C0A-8A57-B1C90DE4F326}
AppName=BikPods
AppVersion={#AppVersion}
AppPublisher=Bikrant
AppCopyright=Copyright (C) 2026 fpndev (rimjoeh) <rimjoeh@gmail.com>. Modified 2026 by Bikrant.
LicenseFile=TERMS.rtf
VersionInfoVersion={#AppVersion}
UninstallDisplayName=BikPods
UninstallDisplayIcon={app}\BikPods.exe
DefaultDirName={autopf}\BikPods
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
SetupIconFile=..\src\WPods\Assets\WPods.ico
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=yes
CloseApplicationsFilter=BikPods.exe
RestartApplications=no
RestartIfNeededByRun=no
SetupLogging=yes
OutputDir=..\dist
OutputBaseFilename=BikPods-Setup

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: startup; Description: "Start BikPods when I sign in"; Check: IsFirstInstall

[InstallDelete]
Type: files; Name: "{app}\*.old-*"
Type: files; Name: "{commonappdata}\BikPods\logs\service.1.log"
Type: filesandordirs; Name: "{app}\web"
Type: filesandordirs; Name: "{app}\locales"
Type: filesandordirs; Name: "{app}\licenses"

[Files]
Source: "..\.build\publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "drivers.ps1"; DestDir: "{app}\drivers"; Flags: ignoreversion
Source: "..\.build\deps\{#UsbipSetup}"; Flags: dontcopy
Source: "low-latency.ps1"; Flags: dontcopy
Source: "stereo-mic.ps1"; Flags: dontcopy

[UninstallDelete]
Type: files; Name: "{app}\drivers\installed.txt"
Type: filesandordirs; Name: "{commonappdata}\BikPods\updates"

[Icons]
Name: "{autoprograms}\BikPods"; Filename: "{app}\BikPods.exe"
Name: "{autodesktop}\BikPods"; Filename: "{app}\BikPods.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\BikPods.exe"; Parameters: "--register-startup"; Tasks: startup; Check: IsFirstInstall; Flags: runasoriginaluser waituntilterminated
Filename: "{app}\BikPods.exe"; Description: "{cm:LaunchProgram,BikPods}"; Check: not FromService; Flags: postinstall runasoriginaluser nowait

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\drivers\drivers.ps1"" -Uninstall"; Flags: runhidden waituntilterminated logoutput; RunOnceId: "Drivers"

[Code]
const
  DotNetUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';
  DotNetFile = 'windowsdesktop-runtime-win-x64.exe';
  WebView2Url = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703';
  WebView2File = 'MicrosoftEdgeWebview2Setup.exe';
  WebView2Key = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  UsbipSetup = '{#UsbipSetup}';
  ServiceName = 'BikPodsService';
  WPodsKey = 'SOFTWARE\BikPods';
  NotMicrosoftSigned = 22352;
  SystemCodeIntegrityInformation = 103;
  CodeIntegrityOptionTestSign = 2;
  BitLockerOff = 0;
  BitLockerSuspended = 10;
  BitLockerOn = 11;
  BitLockerConverting = 12;
  BcdTestSigningSet = 10;

type
  TCodeIntegrityInformation = record
    Length: Cardinal;
    Options: Cardinal;
  end;

var
  DownloadPage: TDownloadWizardPage;
  BluetoothPage: TOutputMsgWizardPage;
  AdapterChecked: Boolean;
  LeavePage: TWizardPage;
  LeaveTestModeBox: TNewCheckBox;
  FirmwareButton: TNewButton;
  RecoveryKeyBox: TNewCheckBox;
  BitLockerStatus: Integer;
  TestModeConfigured: Boolean;
  TestModeTurnedOff: Boolean;
  ClosingForFirmware: Boolean;
  RemoveSettings: Boolean;
  FirstInstall: Boolean;
  PreviousVersion: String;
  AdapterRestored: Boolean;
  UsbipKept: Boolean;
  UsbipRemoved: Boolean;
  ServiceKeptForLater: Boolean;
  BitLockerSuspendedByRun: Boolean;
  UsbipJustInstalled: Boolean;
  MovedAsideStamp: String;
  FilesInstalled: Boolean;

function OriginalWPodsInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\WPodsService') or
    RegKeyExists(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{08E1B0A8-4D58-46F6-B9EC-006F5CC3A69F}_is1');
end;

function InitializeSetup: Boolean;
begin
  if OriginalWPodsInstalled then begin
    SuppressibleMsgBox('WPods is installed on this PC. BikPods and WPods both take over your Bluetooth adapter, so ' +
      'only one can be installed. Uninstall WPods in Windows Settings, Apps, restart, and run this Setup again.',
      mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;
  FirstInstall := not RegKeyExists(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F2D7C1E-93B4-4C0A-8A57-B1C90DE4F326}_is1');
  if not RegQueryStringValue(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F2D7C1E-93B4-4C0A-8A57-B1C90DE4F326}_is1',
    'DisplayVersion', PreviousVersion) then
    PreviousVersion := '';
  Result := True;
end;

function IsFirstInstall: Boolean;
begin
  Result := FirstInstall;
end;

function FromService: Boolean;
begin
  Result := ExpandConstant('{param:FROMSERVICE|0}') = '1';
end;

function NtQuerySystemInformation(InfoClass: Integer; var Info: TCodeIntegrityInformation; InfoLength: Cardinal;
  var ReturnLength: Cardinal): Integer;
  external 'NtQuerySystemInformation@ntdll.dll stdcall';

function PowerShell: String;
begin
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

function PSString(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '''', '''''', True);
  Result := '''' + Result + '''';
end;

function Who: String;
begin
  if IsUninstaller then
    Result := 'Uninstall'
  else
    Result := 'Setup';
end;

function WPodsFlag(const Name: String): Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, WPodsKey, Name, Value) and (Value = 1);
end;

function TestSigningByWPods: Boolean;
begin
  Result := WPodsFlag('TestSigningByWPods');
end;

procedure DeleteTestSigningMarker;
begin
  RegDeleteValue(HKLM64, WPodsKey, 'TestSigningByWPods');
  RegDeleteKeyIfEmpty(HKLM64, WPodsKey);
end;

function TestSigningOn: Boolean;
var
  Info: TCodeIntegrityInformation;
  ReturnLength: Cardinal;
begin
  Info.Length := 8;
  Info.Options := 0;
  Result := (NtQuerySystemInformation(SystemCodeIntegrityInformation, Info, 8, ReturnLength) = 0) and
    ((Info.Options and CodeIntegrityOptionTestSign) <> 0);
end;

function SecureBootOn: Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, 'SYSTEM\CurrentControlSet\Control\SecureBoot\State',
    'UEFISecureBootEnabled', Value) and (Value = 1);
end;

function BitLocker(const Action: String; const RebootCount: Integer): Integer;
var
  Code: Integer;
begin
  if not Exec(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
    '$ErrorActionPreference = ''Stop''; try { ' +
    '$v = Get-CimInstance -Namespace root/CIMV2/Security/MicrosoftVolumeEncryption -ClassName Win32_EncryptableVolume | ' +
    'Where-Object DriveLetter -eq $env:SystemDrive; $a = ' + PSString(Action) + '; ' +
    'if (-not $v) { if ($a -eq ''resume'') { exit 0 }; exit 1 }; ' +
    'if ($a -eq ''resume'') { ' +
    'if ((Invoke-CimMethod -InputObject $v -MethodName EnableKeyProtectors).ReturnValue -eq 0) { exit 0 }; exit 1 }; ' +
    '$p = (Invoke-CimMethod -InputObject $v -MethodName GetProtectionStatus).ProtectionStatus; ' +
    'if ($p -eq 0) { $c = (Invoke-CimMethod -InputObject $v -MethodName GetConversionStatus).ConversionStatus; ' +
    'if ($c -eq 0 -or $c -eq 1) { exit ' + IntToStr(BitLockerOff) + ' }; ' +
    'if ($c -ge 2 -and $c -le 5) { exit ' + IntToStr(BitLockerConverting) + ' }; exit 1 }; ' +
    'if ($p -ne 1) { exit 1 }; ' +
    'if ($a -eq ''status'') { exit ' + IntToStr(BitLockerOn) + ' }; ' +
    'if ((Invoke-CimMethod -InputObject $v -MethodName DisableKeyProtectors ' +
    '-Arguments @{DisableCount = [uint32]' + IntToStr(RebootCount) + '}).ReturnValue -ne 0) { exit 1 }; ' +
    'if ((Invoke-CimMethod -InputObject $v -MethodName GetProtectionStatus).ProtectionStatus -ne 0) { exit 1 }; ' +
    'exit ' + IntToStr(BitLockerSuspended) + ' } catch { exit 1 }"', '', SW_HIDE, ewWaitUntilTerminated, Code) then begin
    Log('Could not run PowerShell for BitLocker ' + Action + ': ' + SysErrorMessage(Code));
    Code := -1;
  end;
  Result := Code;
end;

function SuspendBitLocker(const RebootCount: Integer): Integer;
begin
  Result := BitLocker('suspend', RebootCount);
  if Result = BitLockerSuspended then begin
    BitLockerSuspendedByRun := True;
    Log(Format('BitLocker suspended on the OS drive for the next %d restart(s).', [RebootCount]));
  end else if Result = BitLockerOff then
    Log('BitLocker does not protect the OS drive (off or already suspended).')
  else if Result = BitLockerConverting then
    Log('BitLocker is still encrypting or decrypting the OS drive; nothing was changed.')
  else
    Log(Format('Could not confirm that BitLocker is off or suspended on the OS drive (exit code %d).', [Result]));
end;

function BitLockerSafe(const Code: Integer): Boolean;
begin
  Result := (Code = BitLockerOff) or (Code = BitLockerSuspended);
end;

function ResumeBitLocker: Boolean;
begin
  Result := True;
  if not BitLockerSuspendedByRun then
    Exit;
  Result := BitLocker('resume', 0) = BitLockerOff;
  if Result then begin
    BitLockerSuspendedByRun := False;
    Log('BitLocker resumed on the OS drive.');
  end else
    Log('Could not resume BitLocker on the OS drive; it stays suspended for the restarts it was suspended for.');
end;

function BitLockerManualSteps(const RebootCount: Integer): String;
begin
  Result := 'To suspend BitLocker (or Device encryption) yourself, open Windows PowerShell or Terminal as ' +
    'administrator and run:' + #13#10 +
    'manage-bde -protectors -disable ' + ExpandConstant('{sd}') + ' -RebootCount ' + IntToStr(RebootCount) + #13#10#13#10 +
    'Keep your BitLocker recovery key at hand: https://aka.ms/myrecoverykey';
end;

function TestSigningConfigured: Boolean;
var
  Code: Integer;
begin
  Result := Exec(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
    '$ErrorActionPreference = ''Stop''; try { ' +
    '$o = [wmi]''root\wmi:BcdObject.Id=\"{fa926493-6f1c-4193-a414-58f0b2456d1e}\",StoreFilePath=\"\"''; ' +
    '$e = $o.GetElement(0x16000049); ' +
    'if ($e.ReturnValue -and $e.Element.Boolean) { exit ' + IntToStr(BcdTestSigningSet) + ' }; exit 0 ' +
    '} catch { exit 0 }"', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = BcdTestSigningSet);
end;

function TurnTestSigningOff(const ShowDone: Boolean): Boolean;
var
  Code: Integer;
  Manual, Msg: String;
begin
  Result := False;
  Manual := 'To turn Test Mode off yourself:' + #13#10#13#10 + BitLockerManualSteps(2) + #13#10#13#10 +
    'Then run: bcdedit /set testsigning off' + #13#10 + 'Then restart Windows.';
  Code := SuspendBitLocker(2);
  if Code = BitLockerConverting then begin
    SuppressibleMsgBox('Windows Test Mode was left on: BitLocker (or Device encryption) is still encrypting or ' +
      'decrypting drive ' + ExpandConstant('{sd}') + '. Wait until it finishes.' + #13#10#13#10 + Manual,
      mbError, MB_OK, IDOK);
    Exit;
  end;
  if not BitLockerSafe(Code) then begin
    SuppressibleMsgBox('Windows Test Mode was left on: ' + Who + ' could not confirm that BitLocker (or Device ' +
      'encryption) is off or suspended on drive ' + ExpandConstant('{sd}') + '. Turning Test Mode off while ' +
      'BitLocker protects the drive makes Windows ask for the BitLocker recovery key.' + #13#10#13#10 + Manual,
      mbError, MB_OK, IDOK);
    Exit;
  end;
  if not Exec(ExpandConstant('{sys}\bcdedit.exe'), '/set testsigning off', '', SW_HIDE, ewWaitUntilTerminated,
    Code) then
    Log('Could not run bcdedit to turn Windows test signing off: ' + SysErrorMessage(Code))
  else if Code <> 0 then
    Log(Format('Could not turn Windows test signing off (bcdedit exit code %d).', [Code]))
  else begin
    Result := True;
    Log('Windows test signing turned off; it takes effect after a restart.');
    if ShowDone then begin
      Msg := 'Windows Test Mode turns off when you restart Windows.';
      if BitLockerSuspendedByRun then
        Msg := Msg + ' BitLocker is suspended for the next 2 restarts, so restart soon. If you turn Secure Boot ' +
          'back on during one of them, Windows does not ask for the BitLocker recovery key.';
      SuppressibleMsgBox(Msg + #13#10#13#10 +
        'If you turn Secure Boot back on later, suspend BitLocker first, or Windows may ask for the BitLocker ' +
        'recovery key.' + #13#10#13#10 + BitLockerManualSteps(1), mbInformation, MB_OK, IDOK);
    end;
    Exit;
  end;
  ResumeBitLocker;
  SuppressibleMsgBox(Who + ' could not turn Windows Test Mode off.' + #13#10#13#10 + Manual, mbError, MB_OK, IDOK);
end;

function LeaveTestMode(const ShowDone: Boolean): Boolean;
begin
  Result := TurnTestSigningOff(ShowDone);
  if Result then begin
    TestModeTurnedOff := True;
    DeleteTestSigningMarker;
  end;
end;

{ Mirrors the .NET host lookup: registered x64 install location (32-bit registry view), else Program Files\dotnet.
  Preview runtimes (folder names with '-') cannot run a release build, so they don't count. }
function DotNetInstalled: Boolean;
var
  Root: String;
  FindRec: TFindRec;
begin
  Result := False;
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Root) or (Root = '') then begin
    Root := ExpandConstant('{commonpf64}\dotnet');
  end;
  if FindFirst(AddBackslash(Root) + 'shared\Microsoft.WindowsDesktop.App\10.*', FindRec) then begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and (Pos('-', FindRec.Name) = 0) then begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function WebView2InstalledIn(RootKey: Integer): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(RootKey, WebView2Key, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0');
end;

function WebView2Installed: Boolean;
begin
  Result := WebView2InstalledIn(HKLM32) or WebView2InstalledIn(HKCU);
end;

function UsbipInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf64}\USBip\usbip.exe'));
end;

function ServiceWaitsForRestart: Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, 'SOFTWARE\BikPods\Service', 'WaitsForRestart', Value) and (Value = 1);
end;

function ServiceRegistered: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\' + ServiceName);
end;

function RunMicrosoftInstaller(const FileName, Params: String; var ResultCode: Integer): Boolean;
var
  Script: String;
begin
  Script :=
    '$f = [IO.File]::Open(' + PSString(FileName) + ', ''Open'', ''Read'', ''Read''); ' +
    'try { ' +
    '$s = Get-AuthenticodeSignature -LiteralPath ' + PSString(FileName) + '; ' +
    'if ($s.Status -ne ''Valid'' -or ($s.SignerCertificate.SubjectName.Format($true) -split ''\r?\n'') ' +
    '-cnotcontains ''O=Microsoft Corporation'') { exit ' + IntToStr(NotMicrosoftSigned) + ' } ' +
    '$p = [Diagnostics.Process]::Start(' + PSString(FileName) + ', ' + PSString(Params) + '); ' +
    '$p.WaitForExit(); exit $p.ExitCode ' +
    '} finally { $f.Dispose() }';
  Result := Exec(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Script + '"', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function InstallPrerequisite(const Name, FileName, Params: String): String;
var
  Code: Integer;
begin
  DownloadPage.SetText('Installing ' + Name + '...', '');
  if not RunMicrosoftInstaller(ExpandConstant('{tmp}\' + FileName), Params, Code) then
    Result := 'Setup could not verify the ' + Name + ' installer: ' + SysErrorMessage(Code)
  else if Code = NotMicrosoftSigned then
    Result := 'The downloaded ' + Name + ' installer is not signed by Microsoft Corporation. Setup did not run it.'
  else begin
    Log(Format('%s installer exit code: %d', [Name, Code]));
    Result := '';
    if ((FileName = DotNetFile) and not DotNetInstalled) or ((FileName = WebView2File) and not WebView2Installed) then
      Result := Format('%s could not be installed (installer exit code %d).', [Name, Code]);
  end;
end;

function InstallUsbip: String;
var
  Code, I: Integer;
  LogFile: String;
  Lines: TArrayOfString;
begin
  Result := '';
  DownloadPage.SetText('Preparing Bluetooth...', '');
  DownloadPage.Show;
  try
    ExtractTemporaryFile(UsbipSetup);
    LogFile := ExpandConstant('{tmp}\usbip-setup.log');
    if not Exec(ExpandConstant('{tmp}\' + UsbipSetup), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MERGETASKS="!desktopicon" ' +
      '/LOG="' + LogFile + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Result := 'Setup could not install a part BikPods needs for Bluetooth (usbip-win2): ' + SysErrorMessage(Code) +
        ' Nothing was installed.'
    else begin
      Log(Format('usbip-win2 installer exit code: %d', [Code]));
      if UsbipInstalled then begin
        UsbipJustInstalled := True;
        if not RegWriteDWordValue(HKLM64, WPodsKey, 'UsbipInstalledByWPods', 1) then
          Log('Could not record HKLM64\SOFTWARE\BikPods\UsbipInstalledByWPods.');
      end else begin
        if LoadStringsFromFile(LogFile, Lines) then
          for I := 0 to GetArrayLength(Lines) - 1 do
            Log('usbip-win2: ' + Lines[I]);
        Result := Format('Setup could not install a part BikPods needs for Bluetooth (usbip-win2, error %d). ' +
          'Nothing was installed.', [Code]);
      end;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

procedure StopService;
var
  Code: Integer;
  Exe: String;
begin
  Exe := ExpandConstant('{app}\BikPods.Service.exe');
  if not FileExists(Exe) then
    Exit;
  if not ExecAndLogOutput(Exe, '--stop', '', SW_HIDE, ewWaitUntilTerminated, Code, nil) then
    Log('Could not run BikPods.Service.exe --stop: ' + SysErrorMessage(Code))
  else if Code <> 0 then
    Log(Format('BikPods.Service.exe --stop exit code: %d', [Code]));
end;

function ServiceFiles: TArrayOfString;
begin
  SetArrayLength(Result, 6);
  Result[0] := 'BikPods.Service.exe';
  Result[1] := 'BikPods.Service.dll';
  Result[2] := 'System.ServiceProcess.ServiceController.dll';
  Result[3] := 'System.Diagnostics.EventLog.dll';
  Result[4] := 'System.Diagnostics.EventLog.Messages.dll';
  Result[5] := 'wpods_native.dll';
end;

procedure MoveServiceFilesBack;
var
  Names: TArrayOfString;
  I: Integer;
  Path: String;
begin
  if MovedAsideStamp = '' then
    Exit;
  Names := ServiceFiles;
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Path := ExpandConstant('{app}\') + Names[I];
    if FileExists(Path + '.old-' + MovedAsideStamp) and not FileExists(Path) then
      if RenameFile(Path + '.old-' + MovedAsideStamp, Path) then
        Log('Moved ' + Path + ' back.')
      else
        Log('Could not move ' + Path + ' back.');
  end;
  MovedAsideStamp := '';
end;

function MoveServiceFilesAside: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Path: String;
begin
  Result := True;
  Names := ServiceFiles;
  MovedAsideStamp := GetDateTimeString('yyyymmddhhnnss', #0, #0);
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Path := ExpandConstant('{app}\') + Names[I];
    if FileExists(Path) and not RenameFile(Path, Path + '.old-' + MovedAsideStamp) then begin
      Log('Could not move ' + Path + ' aside.');
      MoveServiceFilesBack;
      Result := False;
      Exit;
    end;
  end;
end;

procedure DeleteServiceFilesAside;
var
  F: TFindRec;
begin
  if FindFirst(ExpandConstant('{app}\*.old-*'), F) then
    try
      repeat
      begin
        DelayDeleteFile(ExpandConstant('{app}\') + F.Name, 20);
        if FileExists(ExpandConstant('{app}\') + F.Name) then
          Log('Could not delete ' + F.Name);
      end
      until not FindNext(F);
    finally
      FindClose(F);
    end;
end;

procedure LogBluetoothDevices(const Stage: String);
var
  Code: Integer;
begin
  ExecAndLogOutput(PowerShell, '-NoProfile -NonInteractive -Command "' +
    '$o = @(''=== ' + Stage + ' '' + (Get-Date -Format ''yyyy-MM-dd HH:mm:ss'')); ' +
    '$p = @{}; foreach ($d in Get-PnpDevice -ErrorAction SilentlyContinue) { $p[$d.InstanceId] = $d }; ' +
    'foreach ($c in ''BTHLE'', ''BTHLEDevice'', ''BTHENUM'') { ' +
    'foreach ($k in Get-ChildItem (''HKLM:\SYSTEM\CurrentControlSet\Enum\'' + $c) -ErrorAction SilentlyContinue) { ' +
    'foreach ($i in Get-ChildItem $k.PSPath) { $id = $c + ''\'' + $k.PSChildName + ''\'' + $i.PSChildName; ' +
    'if ($c -eq ''BTHENUM'' -and $id -notmatch ''Dev_|00001124|00001812'') { continue }; ' +
    '$d = $p[$id]; $o += (''{0} | present={1} | {2}'' -f $id, $d.Present, $d.FriendlyName) } } }; ' +
    '$o += ''paired classic: '' + ((Get-ChildItem HKLM:\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices ' +
    '-ErrorAction SilentlyContinue).PSChildName -join '', ''); ' +
    '$o | Add-Content C:\ProgramData\BikPods-bluetooth.txt; $o"', '', SW_HIDE, ewWaitUntilTerminated, Code, nil);
end;

function AddText(const Page: TWizardPage; const Top: Integer; const Text: String): TNewStaticText;
begin
  Result := TNewStaticText.Create(Page);
  Result.Parent := Page.Surface;
  Result.Top := Top;
  Result.Width := Page.SurfaceWidth;
  Result.AutoSize := False;
  Result.WordWrap := True;
  Result.Caption := Text;
  Result.AdjustHeight;
end;

procedure UpdateLeavePage(Sender: TObject);
var
  KeyOk: Boolean;
begin
  KeyOk := True;
  if RecoveryKeyBox <> nil then
    KeyOk := RecoveryKeyBox.Checked;
  WizardForm.NextButton.Enabled := KeyOk or not LeaveTestModeBox.Checked;
  if FirmwareButton <> nil then
    FirmwareButton.Enabled := KeyOk and (LeaveTestModeBox.Checked or not TestModeConfigured);
end;

procedure FirmwareButtonClick(Sender: TObject);
var
  Code: Integer;
  Msg: String;
begin
  Msg := 'Restart into your PC''s firmware settings now?' + #13#10#13#10 + 'Save your work first. Setup closes ' +
    'without updating BikPods; run it again after Windows starts.';
  if LeaveTestModeBox.Checked and not TestModeTurnedOff then
    Msg := Msg + ' Setup turns Test Mode off before the restart.';
  if RecoveryKeyBox <> nil then
    Msg := Msg + ' Setup suspends BitLocker for the restart, but keep your BitLocker recovery key at hand.';
  if MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
    Exit;
  if LeaveTestModeBox.Checked and not TestModeTurnedOff then begin
    if not LeaveTestMode(False) then
      Exit;
  end else if not BitLockerSafe(SuspendBitLocker(1)) then begin
    MsgBox('Setup did not restart: it could not confirm that BitLocker (or Device encryption) is off or suspended ' +
      'on drive ' + ExpandConstant('{sd}') + '. Turning Secure Boot back on while BitLocker protects the drive ' +
      'makes Windows ask for the BitLocker recovery key.' + #13#10#13#10 + BitLockerManualSteps(1), mbError, MB_OK);
    Exit;
  end;
  if not Exec(ExpandConstant('{sys}\shutdown.exe'), '/r /fw /t 0', '', SW_HIDE, ewWaitUntilTerminated, Code) or
    (Code <> 0) then begin
    Log(Format('Could not restart into the firmware settings (code %d).', [Code]));
    MsgBox(Format('Setup could not restart into the firmware settings (error %d). Your PC may not support ' +
      'it.', [Code]), mbError, MB_OK);
    Exit;
  end;
  Log('Restarting into the firmware settings.');
  ClosingForFirmware := True;
  WizardForm.Close;
end;

procedure CreateLeavePage(const AfterID: Integer);
var
  Text: TNewStaticText;
  Memo: TNewMemo;
  Top: Integer;
begin
  LeavePage := CreateCustomPage(AfterID, 'Leave Test Mode',
    'Windows Test Mode is on. This version of BikPods no longer needs it.');
  Text := AddText(LeavePage, 0, 'Older versions of BikPods needed Windows Test Mode. If you tick the box, Setup ' +
    'turns it off after it installs BikPods; it takes effect when you restart Windows. Leave it on if other software ' +
    'you use needs it.');
  Top := Text.Top + Text.Height + ScaleY(6);
  LeaveTestModeBox := TNewCheckBox.Create(LeavePage);
  LeaveTestModeBox.Parent := LeavePage.Surface;
  LeaveTestModeBox.Top := Top;
  LeaveTestModeBox.Width := LeavePage.SurfaceWidth;
  LeaveTestModeBox.Height := ScaleY(17);
  LeaveTestModeBox.Caption := 'Turn Windows Test Mode off';
  LeaveTestModeBox.Checked := TestSigningByWPods;
  LeaveTestModeBox.OnClick := @UpdateLeavePage;
  Top := Top + LeaveTestModeBox.Height + ScaleY(12);

  if not SecureBootOn then begin
    Text := AddText(LeavePage, Top, 'Secure Boot is off too. Setup cannot turn it back on, but you can ' +
      '(if your PC supports it):' + #13#10 +
      '1. Click the button below to restart into your PC''s firmware settings (Test Mode must be off first).' + #13#10 +
      '2. Find Secure Boot (often under Boot or Security) and set it to Enabled.' + #13#10 +
      '3. Save and exit.');
    Top := Text.Top + Text.Height + ScaleY(6);
    FirmwareButton := TNewButton.Create(LeavePage);
    FirmwareButton.Parent := LeavePage.Surface;
    FirmwareButton.Top := Top;
    FirmwareButton.Width := ScaleX(220);
    FirmwareButton.Height := WizardForm.NextButton.Height;
    FirmwareButton.Caption := 'Restart into firmware settings...';
    FirmwareButton.OnClick := @FirmwareButtonClick;
    Top := Top + FirmwareButton.Height + ScaleY(12);
  end;

  if BitLockerStatus <> BitLockerOff then begin
    RecoveryKeyBox := TNewCheckBox.Create(LeavePage);
    RecoveryKeyBox.Parent := LeavePage.Surface;
    RecoveryKeyBox.Height := ScaleY(17);
    RecoveryKeyBox.Top := LeavePage.SurfaceHeight - RecoveryKeyBox.Height;
    RecoveryKeyBox.Width := LeavePage.SurfaceWidth;
    RecoveryKeyBox.Caption := 'I have my BitLocker recovery key or BitLocker is off';
    RecoveryKeyBox.OnClick := @UpdateLeavePage;
    Memo := TNewMemo.Create(LeavePage);
    Memo.Parent := LeavePage.Surface;
    Memo.Top := Top;
    Memo.Width := LeavePage.SurfaceWidth;
    Memo.Height := RecoveryKeyBox.Top - ScaleY(6) - Top;
    Memo.ScrollBars := ssVertical;
    Memo.ReadOnly := True;
    Memo.WantReturns := False;
    Memo.Font.Style := [fsBold];
    if BitLockerStatus = BitLockerOn then
      Memo.Text := 'BitLocker is on for drive ' + ExpandConstant('{sd}') + '.'
    else
      Memo.Text := 'Setup could not confirm that BitLocker is off for drive ' + ExpandConstant('{sd}') + '.';
    Memo.Text := Memo.Text + ' Turning Test Mode off and turning Secure Boot back on both change what BitLocker ' +
      'checks when Windows starts. Windows may then ask for your 48-digit BitLocker recovery key at the next ' +
      'start.' + #13#10#13#10 + 'Get it now from https://aka.ms/myrecoverykey (or your printout or USB key) before ' +
      'you continue. Setup suspends BitLocker before it changes anything, but keep the key at hand.';
  end;
end;

function NeedsLeavePage: Boolean;
begin
  Result := False;
  if WizardSilent or (FirstInstall and not TestSigningByWPods) then
    Exit;
  TestModeConfigured := TestSigningConfigured;
  Result := TestModeConfigured or TestSigningOn;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
  BluetoothPage := CreateOutputMsgPage(wpLicense, 'Bluetooth', 'What happens to your Bluetooth.',
    'BikPods works through your PC''s Bluetooth. Your other Bluetooth devices (headphones, speakers, mice, ' +
    'keyboards, controllers) keep working as before, and you don''t need to pair them again.' + #13#10#13#10 +
    'While Setup runs, Bluetooth turns off for a short while, and your USB devices (including keyboard and ' +
    'mouse) may disconnect for a moment. If Setup asks you to restart Windows, Bluetooth comes back after the ' +
    'restart.' + #13#10#13#10 +
    'If something goes wrong, or when you uninstall BikPods, your Bluetooth goes back to how it was before.' + #13#10#13#10 +
    'Includes usbip-win2 (c) 2021-2026 Vadym Hrynchyshyn, BSD 2-Clause License');
  if NeedsLeavePage then begin
    BitLockerStatus := BitLocker('status', 0);
    CreateLeavePage(BluetoothPage.ID);
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = BluetoothPage.ID) and ServiceRegistered;
end;

function AdapterProblem: Integer;
begin
  if not Exec(PowerShell, '-NoProfile -NonInteractive -Command "' +
    '$r = @(Get-PnpDevice -PresentOnly -Class Bluetooth -ErrorAction Ignore | Where-Object { $_.InstanceId -notmatch ''^BTH'' } | ForEach-Object InstanceId); ' +
    'if (($r.Count -eq 0) -or ($r | Where-Object { $_ -match ''^USB\\VID_'' })) { exit 0 }; exit 3"', '', SW_HIDE,
    ewWaitUntilTerminated, Result) then
    Result := 0;
  Log(Format('Bluetooth adapter check: %d', [Result]));
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Problem: Integer;
begin
  if LeavePage <> nil then
    if CurPageID = LeavePage.ID then
      UpdateLeavePage(nil);
  if (CurPageID = BluetoothPage.ID) and not AdapterChecked then begin
    AdapterChecked := True;
    Problem := AdapterProblem;
    if Problem = 3 then
      BluetoothPage.MsgLabel.Caption := 'Warning: your PC''s Bluetooth adapter isn''t connected over USB, so BikPods ' +
        'can''t work with it (error B3). A USB Bluetooth adapter, such as a small USB dongle, works.' + #13#10#13#10 +
        BluetoothPage.MsgLabel.Caption;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if ClosingForFirmware then
    Confirm := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedDotNet, NeedWebView2: Boolean;
begin
  Result := '';
  NeedDotNet := not DotNetInstalled;
  NeedWebView2 := not WebView2Installed;
  if NeedDotNet or NeedWebView2 then begin
    DownloadPage.Clear;
    if NeedDotNet then
      DownloadPage.Add(DotNetUrl, DotNetFile, '');
    if NeedWebView2 then
      DownloadPage.Add(WebView2Url, WebView2File, '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if DownloadPage.AbortedByUser then
          Result := 'The download was canceled.'
        else
          Result := 'Setup could not download ' + DownloadPage.LastBaseNameOrUrl + ': ' + GetExceptionMessage;
      end;
      if (Result = '') and NeedDotNet then
        Result := InstallPrerequisite('the .NET 10 Desktop Runtime', DotNetFile, '/install /quiet /norestart');
      if (Result = '') and NeedWebView2 then
        Result := InstallPrerequisite('the Microsoft Edge WebView2 Runtime', WebView2File, '/silent /install');
    finally
      DownloadPage.Hide;
    end;
  end;
  if (Result = '') and not UsbipInstalled then
    Result := InstallUsbip;
end;

procedure StopWPods;
var
  Code: Integer;
begin
  Exec(PowerShell, '-NoProfile -NonInteractive -Command "Get-Process BikPods -ErrorAction Ignore | ' +
    'Where-Object Path -eq ' + PSString(ExpandConstant('{app}\BikPods.exe')) + ' | ' +
    'ForEach-Object { $_.Kill(); $_.WaitForExit(10000) | Out-Null }"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function LegacyDriversLeft: Boolean;
begin
  Result := DirExists(ExpandConstant('{app}\drivers\NTAPD')) or DirExists(ExpandConstant('{app}\drivers\NTA2DPVM')) or
    FileExists(ExpandConstant('{app}\drivers\installed.txt'));
end;

procedure RemoveLegacyDrivers;
var
  Code: Integer;
begin
  WizardForm.StatusLabel.Caption := 'Removing the drivers older versions of BikPods used...';
  if not ExecAndLogOutput(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{app}\drivers\drivers.ps1') + '" -Uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code, nil) then
    SuppressibleMsgBox('Setup could not start removing the drivers older versions of BikPods used: ' +
      SysErrorMessage(Code) + #13#10#13#10 + 'Run Setup again to retry.', mbError, MB_OK, IDOK)
  else if Code = 3010 then
    Log('Old BikPods drivers removed; Windows finishes removing them at the next restart.')
  else if Code <> 0 then
    SuppressibleMsgBox(Format('Setup could not remove all the drivers older versions of BikPods used (error %d). ' +
      'Run Setup again to retry. Details are in the setup log:' + #13#10 + '%s', [Code,
      ExpandConstant('{log}')]), mbError, MB_OK, IDOK);
end;

procedure RunUpdateStep(Script: String);
var
  Code: Integer;
begin
  ExtractTemporaryFile(Script);
  if not ExecAndLogOutput(PowerShell, '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{tmp}\' + Script) + '" -PreviousVersion ' + AddQuotes(PreviousVersion), '', SW_HIDE,
    ewWaitUntilTerminated, Code, nil) then
    Log('Could not run ' + Script + ': ' + SysErrorMessage(Code))
  else if Code <> 0 then
    Log(Format('%s exit code: %d', [Script, Code]));
end;

procedure RunUpdateSteps;
begin
  if PreviousVersion = '' then
    Exit;
  RunUpdateStep('low-latency.ps1');
  RunUpdateStep('stereo-mic.ps1');
end;

procedure InstallService;
var
  Code: Integer;
  Params: String;
begin
  WizardForm.StatusLabel.Caption := 'Setting up the Bluetooth adapter...';
  Params := '--install';
  if UsbipJustInstalled or ServiceWaitsForRestart then
    Params := '--install --no-start';
  if not ExecAndLogOutput(ExpandConstant('{app}\BikPods.Service.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated,
    Code, nil) then
    SuppressibleMsgBox('BikPods was installed, but Setup could not start setting up its background service: ' +
      SysErrorMessage(Code) + #13#10#13#10 + 'Run Setup again to retry.', mbError, MB_OK, IDOK)
  else if Code <> 0 then
    SuppressibleMsgBox(Format('BikPods was installed, but its background service could not be set up (error %d). ' +
      'BikPods cannot connect to your AirPods until it is.' + #13#10#13#10 +
      'Run Setup again to retry. Details are in the setup log:' + #13#10 + '%s', [Code, ExpandConstant('{log}')]),
      mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then begin
    StopWPods;
    LogBluetoothDevices('install: before');
    if not MoveServiceFilesAside then
      StopService;
  end else if CurStep = ssPostInstall then begin
    FilesInstalled := True;
    if LegacyDriversLeft then
      RemoveLegacyDrivers;
    StopService;
    RunUpdateSteps;
    InstallService;
    if LeavePage <> nil then
      if LeaveTestModeBox.Checked and not TestModeTurnedOff then begin
        WizardForm.StatusLabel.Caption := 'Turning Windows Test Mode off...';
        LeaveTestMode(True);
      end;
  end;
end;

procedure DeinitializeSetup;
begin
  if not FilesInstalled then
    MoveServiceFilesBack;
end;

function NeedRestart: Boolean;
begin
  Result := (UsbipJustInstalled or ServiceWaitsForRestart) and not FromService;
end;

function KeepServiceForLater: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  Dir: String;
begin
  Result := FileExists(ExpandConstant('{app}\BikPods.Service.exe'));
  if not Result then
    Exit;
  Dir := ExpandConstant('{tmp}\svc');
  ForceDirectories(Dir);
  Names := ServiceFiles;
  SetArrayLength(Names, GetArrayLength(Names) + 2);
  Names[GetArrayLength(Names) - 2] := 'BikPods.Service.deps.json';
  Names[GetArrayLength(Names) - 1] := 'BikPods.Service.runtimeconfig.json';
  for I := 0 to GetArrayLength(Names) - 1 do
    if FileExists(ExpandConstant('{app}\') + Names[I]) and
      not FileCopy(ExpandConstant('{app}\') + Names[I], Dir + '\' + Names[I], False) then begin
      Log('Could not copy ' + Names[I] + ' for the late service removal.');
      Result := False;
      Exit;
    end;
  Result := MoveServiceFilesAside;
end;

procedure UninstallService(const Exe: String);
var
  Code, RestoreCode: Integer;
begin
  AdapterRestored := True;
  if not FileExists(Exe) then begin
    AdapterRestored := not ServiceRegistered;
    if not AdapterRestored then begin
      Log('BikPods.Service.exe is missing but the service is registered: the adapter cannot be given back.');
      SuppressibleMsgBox('Uninstall could not give your Bluetooth adapter back to Windows: a BikPods file is missing. ' +
        'It kept usbip-win2. Install BikPods again, then uninstall it.', mbError, MB_OK, IDOK);
    end;
    Exit;
  end;
  if Exec(Exe, '--uninstall', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
    Exit;
  Log(Format('BikPods.Service.exe --uninstall failed (code %d).', [Code]));
  if not Exec(Exe, '--restore-native', '', SW_HIDE, ewWaitUntilTerminated, RestoreCode) then
    RestoreCode := 1;
  AdapterRestored := RestoreCode = 0;
  if AdapterRestored then
    SuppressibleMsgBox(Format('Uninstall could not remove the BikPods background service (error %d), but it gave your ' +
      'Bluetooth adapter back to Windows.', [Code]), mbError, MB_OK, IDOK)
  else begin
    Log(Format('BikPods.Service.exe --restore-native failed (code %d).', [RestoreCode]));
    SuppressibleMsgBox(Format('Uninstall could not give your Bluetooth adapter back to Windows (error %d), so it ' +
      'kept usbip-win2. If Bluetooth does not work after you restart Windows, install BikPods again.', [Code]),
      mbError, MB_OK, IDOK);
  end;
end;

procedure UninstallUsbip;
var
  Code: Integer;
  Uninstaller: String;
begin
  if not WPodsFlag('UsbipInstalledByWPods') then
    Exit;
  if not AdapterRestored then begin
    UsbipKept := True;
    Exit;
  end;
  Uninstaller := ExpandConstant('{commonpf64}\USBip\unins000.exe');
  if not FileExists(Uninstaller) then
    Exit;
  UsbipRemoved := Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated,
    Code) and (Code = 0);
  if not UsbipRemoved then begin
    UsbipKept := True;
    Log(Format('Could not uninstall usbip-win2 (code %d).', [Code]));
    SuppressibleMsgBox(Format('Uninstall could not remove usbip-win2 (error %d). You can remove it yourself in ' +
      'Windows Settings, Apps.', [Code]), mbError, MB_OK, IDOK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Startup: String;
  ReplugCode: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    RemoveSettings := SuppressibleMsgBox('Also remove your BikPods settings?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2,
      IDNO) = IDYES;
    StopWPods;
    LogBluetoothDevices('uninstall: before');
    ServiceKeptForLater := KeepServiceForLater;
    if not ServiceKeptForLater then
      UninstallService(ExpandConstant('{app}\BikPods.Service.exe'));
  end else if CurUninstallStep = usPostUninstall then begin
    if ServiceKeptForLater then begin
      UninstallService(ExpandConstant('{tmp}\svc\BikPods.Service.exe'));
      DeleteServiceFilesAside;
    end;
    LogBluetoothDevices('uninstall: adapter back on its own driver');
    if RegQueryStringValue(HKCU, RunKey, 'BikPods', Startup) and
      (Pos(Lowercase(ExpandConstant('{app}\BikPods.exe')), Lowercase(Startup)) > 0) then
      RegDeleteValue(HKCU, RunKey, 'BikPods');
    if RemoveSettings then begin
      DelTree(ExpandConstant('{localappdata}\BikPods'), True, True, True);
      RegDeleteValue(HKCU, 'SOFTWARE\BikPods', 'AutoUpdate');
      RegDeleteKeyIfEmpty(HKCU, 'SOFTWARE\BikPods');
    end;
    UninstallUsbip;
    if UsbipRemoved and ServiceKeptForLater then
      Exec(ExpandConstant('{tmp}\svc\BikPods.Service.exe'), '--replug', '', SW_HIDE, ewWaitUntilTerminated, ReplugCode);
    LogBluetoothDevices('uninstall: after usbip-win2');
    if TestSigningByWPods then begin
      if SuppressibleMsgBox('Turn Windows Test Mode off as well? This takes effect after you restart Windows.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2,
        IDNO) = IDYES then
        TurnTestSigningOff(True);
    end;
    if UsbipKept then
      DeleteTestSigningMarker
    else
      RegDeleteKeyIncludingSubkeys(HKLM64, WPodsKey);
  end;
end;
