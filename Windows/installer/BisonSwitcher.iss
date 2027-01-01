; Bison Switcher — installer (Inno Setup 6).
; Build:  ISCC.exe installer\BisonSwitcher.iss  [/DMyAppVersion=1.2.1]
; Expects the single-file app at ..\publish-ua\BisonSwitcher.exe (build-ua.cmd / CI).
; Per-user install: no admin rights, no UAC prompt.

#ifndef MyAppVersion
  #define MyAppVersion "1.13.2"
#endif
#define MyAppName "Bison Switcher"
#define MyAppExeName "BisonSwitcher.exe"
#define MyPublisher "iEuegene"
#define MyUrl "https://github.com/iEuegene/Bison-Switcher"

[Setup]
; Keep this GUID: it identifies the app for upgrades and uninstall.
AppId={{B1505A17-C4E2-4F7B-9A3D-2E8F6C1B5A90}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyPublisher}
AppPublisherURL={#MyUrl}
AppSupportURL={#MyUrl}
AppUpdatesURL={#MyUrl}/releases
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} — інсталятор
DefaultDirName={localappdata}\Programs\BisonSwitcher
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableDirPage=auto
PrivilegesRequired=lowest
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\BisonSwitcher.ico
OutputDir=output
OutputBaseFilename=BisonSwitcherSetup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

; Same look as the app: slate panel on welcome/finish, BS mark in the header.
WizardStyle=modern
WizardImageFile=art\wizard-100.bmp,art\wizard-125.bmp,art\wizard-150.bmp,art\wizard-175.bmp,art\wizard-200.bmp,art\wizard-250.bmp
WizardSmallImageFile=art\wizard-small-100.bmp,art\wizard-small-125.bmp,art\wizard-small-150.bmp,art\wizard-small-175.bmp,art\wizard-small-200.bmp,art\wizard-small-250.bmp
WizardImageBackColor=$005F4745
WizardSmallImageBackColor=clWhite

[Languages]
Name: "ukrainian"; MessagesFile: "compiler:Languages\Ukrainian.isl"

[Messages]
ukrainian.WelcomeLabel1=Вітаємо в Bison Switcher
ukrainian.WelcomeLabel2=Автоперемикач розкладки UA ↔ EN для Windows.%n%nНабрали "ghbdsn", отримали "привіт". Програма сама помічає слова, набрані не в тій розкладці, і виправляє їх на пробілі, Tab або Enter.%n%nВстановлення займе кілька секунд і не потребує прав адміністратора.
ukrainian.FinishedHeadingLabel=Bison Switcher встановлено
ukrainian.FinishedLabel=Програма працює у треї: шукайте значок BS біля годинника. Клік по ній відкриває налаштування.%n%nЯкщо Windows колись спитає про незнайомого видавця, це нормально: програма не підписана платним сертифікатом.
ukrainian.ClickFinish=Натисніть "Завершити".

[CustomMessages]
ukrainian.TaskStartup=Запускати разом з Windows (рекомендовано)
ukrainian.TaskDesktop=Ярлик на робочому столі
ukrainian.GroupStartup=Запуск:
ukrainian.GroupIcons=Ярлики:
ukrainian.LaunchApp=Запустити Bison Switcher
ukrainian.FeaturesTitle=Що вміє Bison Switcher
ukrainian.FeaturesSubtitle=Коротко про головне, решта в налаштуваннях програми.
ukrainian.RemoveSettings=Видалити також ваші налаштування Bison Switcher (словник, виключення, правила)?

[Tasks]
Name: "startup"; Description: "{cm:TaskStartup}"; GroupDescription: "{cm:GroupStartup}"
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:GroupIcons}"; Flags: unchecked

[Files]
Source: "..\publish-ua\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Автоперемикач розкладки UA ↔ EN"
Name: "{userdesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Not on a silent update: it would switch autostart back on for those who turned it off in
; the app, and start a second, normal copy next to the admin-mode task.
; Same autostart entry the app's own "Запускати разом з Windows" toggle uses.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "BisonSwitcher"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: startup; Check: MaySetAutostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent; Check: not AdminTaskExists
; Silent update started from the app: bring the app back afterwards.
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: WizardSilent and not AdminTaskExists
; Admin mode: only the task starts BS with the rights the user gave it.
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN ""Bison Switcher (admin)"""; Flags: runhidden nowait; Check: AdminTaskExists

[Code]
const
  BrandInk    = $0032201B;  { #1B2032 as BGR }
  BrandOrange = $001F9AFF;  { #FF9A1F }
  BrandMuted = $00606060;
  AdminTask = 'Bison Switcher (admin)';  { the same name as in StartupManager.cs }
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B1505A17-C4E2-4F7B-9A3D-2E8F6C1B5A90}_is1';

var
  FirstInstall: Boolean;

function InitializeSetup(): Boolean;
begin
  FirstInstall := not RegKeyExists(HKCU, UninstallKey);
  Result := True;
end;

function AdminTaskExists(): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "' + AdminTask + '"', '', SW_HIDE,
                 ewWaitUntilTerminated, Code) and (Code = 0);
end;

{ Not on a silent update (the user may have switched it off in the app), and not in admin mode:
  there the task starts BS, and a second, normal copy would get in its way. }
function MaySetAutostart(): Boolean;
begin
  Result := (FirstInstall or not WizardSilent()) and not AdminTaskExists();
end;

function GetCurrentProcessId(): LongWord; external 'GetCurrentProcessId@kernel32.dll stdcall';
function ProcessIdToSessionId(Pid: LongWord; var Session: LongWord): Boolean;
  external 'ProcessIdToSessionId@kernel32.dll stdcall';

{ Only copies in this session: another Windows account runs its own BS from its own folder. }
function KillArgs(const Exe: String): String;
var
  Session: LongWord;
begin
  Result := '/F /IM ' + Exe;
  if ProcessIdToSessionId(GetCurrentProcessId(), Session) then
    Result := Result + ' /FI "SESSION eq ' + IntToStr(Session) + '"';
end;

{ Closes one exe by name. False if a copy is running and Windows did not let us close it. }
function Kill(const Exe: String): Boolean;
var
  Code: Integer;
begin
  { 0 = closed, 128 = not running }
  Result := Exec(ExpandConstant('{sys}\taskkill.exe'), KillArgs(Exe), '', SW_HIDE, ewWaitUntilTerminated, Code)
            and ((Code = 0) or (Code = 128));
end;

function KillAll(): Boolean;
var
  App, Portable: Boolean;
begin
  App := Kill('{#MyAppExeName}');
  Portable := Kill('BisonSwitcherPortable.exe');
  Result := App and Portable;
end;

{ One UAC prompt for the whole command line. }
procedure RunAsAdmin(const Command: String);
var
  Code: Integer;
begin
  ShellExec('runas', ExpandConstant('{cmd}'), '/C ' + Command, ExpandConstant('{sys}'), SW_HIDE,
            ewWaitUntilTerminated, Code);
end;

function KillCommand(): String;
begin
  Result := 'taskkill ' + KillArgs('{#MyAppExeName}') + ' & taskkill ' + KillArgs('BisonSwitcherPortable.exe');
end;

{ The exe is locked while it runs. In admin mode a normal installer may not close it. }
function StopRunningApp(): Boolean;
begin
  Result := KillAll();
  if not Result then
  begin
    RunAsAdmin(KillCommand);
    Result := KillAll();
  end;
end;

{ Closes the app and removes the admin-mode task. Without the exe the task would start, with the
  highest rights, anything put in its place. }
function ClearAdminMode(): Boolean;
var
  Code: Integer;
  Closed: Boolean;
begin
  Closed := KillAll();
  if AdminTaskExists() then
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /F /TN "' + AdminTask + '"', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if not Closed or AdminTaskExists() then
  begin
    RunAsAdmin(KillCommand + ' & schtasks /Delete /F /TN "' + AdminTask + '"');
    Closed := KillAll();
  end;
  Result := Closed and not AdminTaskExists();
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopRunningApp() then
    Result := 'Bison Switcher працює з правами адміністратора, і закрити його не вдалося. Вийдіть з програми через значок у треї і запустіть інсталятор ще раз.';
end;

procedure AddFeature(Page: TWizardPage; var Top: Integer; const Title, Text: String);
var
  Mark: TPanel;
  T, D: TNewStaticText;
begin
  Mark := TPanel.Create(Page);
  Mark.Parent := Page.Surface;
  Mark.Left := 0;
  Mark.Top := Top + ScaleY(2);
  Mark.Width := ScaleX(5);
  Mark.Height := ScaleY(16);
  Mark.BevelOuter := bvNone;
  Mark.Color := BrandOrange;

  T := TNewStaticText.Create(Page);
  T.Parent := Page.Surface;
  T.Left := ScaleX(16);
  T.Top := Top;
  T.Font.Style := [fsBold];
  T.Font.Size := 10;
  T.Font.Color := BrandInk;
  T.Caption := Title;

  D := TNewStaticText.Create(Page);
  D.Parent := Page.Surface;
  D.Left := ScaleX(16);
  D.Top := T.Top + T.Height + ScaleY(2);
  D.Width := Page.SurfaceWidth - ScaleX(16);
  D.AutoSize := False;
  D.WordWrap := True;
  D.Height := ScaleY(30);
  D.Font.Color := BrandMuted;
  D.Caption := Text;

  Top := D.Top + D.Height + ScaleY(8);
end;

procedure InitializeWizard();
var
  Page: TWizardPage;
  Top: Integer;
begin
  Page := CreateCustomPage(wpWelcome, CustomMessage('FeaturesTitle'), CustomMessage('FeaturesSubtitle'));
  Top := 0;
  AddFeature(Page, Top, 'Автовиправлення розкладки',
    '"ghbdsn" → "привіт", "руддщ" → "hello". Словник на 470 тисяч словоформ, працює без інтернету.');
  AddFeature(Page, Top, 'Велика літера на початку речення',
    'Після крапки, ! і ? з''являється сама. Скорочення на кшталт "грн." чи "т. д." не чіпає.');
  AddFeature(Page, Top, 'Ваші правила',
    'Власний словник винятків і нових слів, програми-виключення. Хоткей одразу після заміни скасовує її.');
  AddFeature(Page, Top, 'Англійська там, де треба',
    'Поля email і паролів, адресний рядок браузера: розкладка перемикається сама.');
  AddFeature(Page, Top, 'Приватність',
    'Нічого не надсилає в інтернет і не записує набраний текст. У полях паролів вимикається повністю.');
end;

{ WinGet removes silently, and then nobody is asked: if Windows refuses the rights that admin
  mode needs, nothing is removed at all. Otherwise the question comes first, see below. }
function InitializeUninstall(): Boolean;
begin
  Result := not UninstallSilent() or ClearAdminMode();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SettingsDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { Here and not earlier: until now the user could still say no. }
    if not UninstallSilent() and not ClearAdminMode() then
    begin
      MsgBox('Bison Switcher працює з правами адміністратора. Без вашого дозволу його не можна ані закрити, ані видалити. Нічого не видалено.', mbError, MB_OK);
      Abort();
    end;
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'BisonSwitcher');
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    SettingsDir := ExpandConstant('{userappdata}\BisonSwitcher');
    if DirExists(SettingsDir) and not UninstallSilent() then
      if MsgBox(CustomMessage('RemoveSettings'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(SettingsDir, True, True, True);
  end;
end;
