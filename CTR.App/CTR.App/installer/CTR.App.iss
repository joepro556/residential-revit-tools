; =============================================================================
; CTR.App — Inno Setup installer script
; =============================================================================
; Produces a single-file installer that drops the add-in into
; %APPDATA%\Autodesk\Revit\Addins\2025\ for the current user. Per-user install
; so no admin elevation is required.
;
; To build:
;   1. dotnet build CTR.App.csproj -c Release  (from CTR.App\src)
;   2. iscc CTR.App.iss                        (from this folder)
;      — or right-click the .iss in Explorer and pick "Compile"
;   3. rename the output to CT-R_Installer_<ver>.exe and zip it (manual step)
;
; Output:  installer\Output\CT-R_Installer_<ver>.exe (gitignored — build artifacts)
;
; Prereq:  Inno Setup 6 — https://jrsoftware.org/isinfo.php
; =============================================================================

#define MyAppName      "CT | Revit"
#define MyAppShortName "CT-R"
#define MyAppPublisher "CTR | Community Tools Revit"
#define MyAppUrl       "https://github.com/joepro556/residential-revit-tools"
; MyAppVersion is NOT hardcoded — it is read from the built CTR.App.dll
; below (which is versioned from the repo-root Directory.Build.props). See
; the MyAppVersion #define just after BuildDir.

; AppId is permanent. Never change it — Inno Setup uses it to identify
; "this is an upgrade of the existing install" vs "a fresh install" and
; changing it would orphan every prior install's uninstall entry.
#define MyAppId        "{{B1AABEAE-7C3A-4A4E-8F1F-3F4B2BD4D731}"

#define RevitVersion   "2025"

#ifndef Config
  #define Config       "Release"
#endif

#define BuildDir       "..\src\bin\" + Config + "\net8.0-windows"

; Single source of truth for the version: the built CTR.App.dll, whose
; version comes from the repo-root Directory.Build.props (CtrVersion).
; Build the project (step 1 in the header) before compiling this installer.
#define AppDll BuildDir + "\CTR.App.dll"
#if !FileExists(AppDll)
  #error Build CTR.App (-c Release) before compiling the installer — CTR.App.dll not found in BuildDir.
#endif
; Windows stores four numbers ("1.0.0.0"); VersionInfoVersion needs that form.
; Everything people see uses the short form: trailing ".0" parts dropped, keeping
; at least major.minor ("1.0.0.0" -> "1.0", "0.9.7.0" -> "0.9.7", "1.2.3.4" stays).
#define MyAppVersionFull GetVersionNumbersString(AppDll)
#define VerTrim1 (Copy(MyAppVersionFull, Len(MyAppVersionFull) - 1, 2) == ".0") && (Pos(".", Copy(MyAppVersionFull, Pos(".", MyAppVersionFull) + 1, 100)) > 0) ? Copy(MyAppVersionFull, 1, Len(MyAppVersionFull) - 2) : MyAppVersionFull
#define MyAppVersion (Copy(VerTrim1, Len(VerTrim1) - 1, 2) == ".0") && (Pos(".", Copy(VerTrim1, Pos(".", VerTrim1) + 1, 100)) > 0) ? Copy(VerTrim1, 1, Len(VerTrim1) - 2) : VerTrim1
#pragma message "CT-R installer version: " + MyAppVersion + " (file version " + MyAppVersionFull + ")"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}
AppMutex=CTR.App.Installer.Mutex
VersionInfoVersion={#MyAppVersionFull}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} setup
VersionInfoProductName={#MyAppName}

; Per-user install — drops everything into %APPDATA%\Autodesk\Revit\Addins\
DefaultDirName={userappdata}\Autodesk\Revit\Addins\{#RevitVersion}
DisableDirPage=yes
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\CTR\CTR.App.dll

OutputBaseFilename=CTR.App.Setup-{#MyAppVersion}
OutputDir=Output
Compression=lzma2/ultra
SolidCompression=yes
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64
WizardStyle=modern

; ---- Branding -------------------------------------------------------------
; Art is generated from branding\source\InstallerSplash.svg (banner),
; InstallerSmall.svg (per-page logo) and Icon.svg (setup-exe icon); Splash.svg
; there is the source of the runtime Resources\Sprites\Splash.png. The BMP/ICO
; set under branding\ is checked in; regenerate it if the SVGs change. Each
; directive lists every DPI size comma-separated — Inno picks the closest match.
SetupIconFile=branding\Icon.ico
WizardImageFile=branding\WizardImage-164x314.bmp,branding\WizardImage-192x386.bmp,branding\WizardImage-246x459.bmp,branding\WizardImage-273x556.bmp,branding\WizardImage-328x604.bmp,branding\WizardImage-355x700.bmp,branding\WizardImage-410x797.bmp,branding\WizardImage-464x891.bmp
WizardSmallImageFile=branding\WizardSmall-55x55.bmp,branding\WizardSmall-64x68.bmp,branding\WizardSmall-83x80.bmp,branding\WizardSmall-92x97.bmp,branding\WizardSmall-110x106.bmp,branding\WizardSmall-119x123.bmp,branding\WizardSmall-138x140.bmp,branding\WizardSmall-146x148.bmp

; If Revit is running, the .dll is locked — Inno will detect this via the
; "files in use" check and offer to retry or to close Revit and proceed.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

; -----------------------------------------------------------------------------
; Files
; -----------------------------------------------------------------------------
; NEVER add admin.unlock to this section. It is hand-distributed by the
; CTR owner to a small group of admins and must never ship in installers
; or other public distros — its sole purpose is to gate the Schema Viewer's
; edit-defaults mode. Every Source entry below is explicit and named; the
; build output is not bulk-globbed, so accidental inclusion isn't possible
; unless someone edits this file.
[Files]
; Manifest at the top level of Addins\<ver>\
Source: "{#BuildDir}\CTR.App.addin";                  DestDir: "{app}";         Flags: ignoreversion

; Main assemblies into the CTR\ subfolder
Source: "{#BuildDir}\CTR.App.dll";                    DestDir: "{app}\CTR"; Flags: ignoreversion
Source: "{#BuildDir}\CTR.App.pdb";                    DestDir: "{app}\CTR"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#BuildDir}\CTR.App.dll.config";             DestDir: "{app}\CTR"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#BuildDir}\CTR.App.deps.json";              DestDir: "{app}\CTR"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#BuildDir}\CTR.Core.dll";                   DestDir: "{app}\CTR"; Flags: ignoreversion
Source: "{#BuildDir}\CTR.Core.pdb";                   DestDir: "{app}\CTR"; Flags: ignoreversion skipifsourcedoesntexist

; Nodify (MIT) - WPF node-editor controls behind the Logic Graph's Native Graph tab
Source: "{#BuildDir}\Nodify.dll";                         DestDir: "{app}\CTR"; Flags: ignoreversion
; gong-wpf-dragdrop (BSD-3) - drag and drop behind the Logic Graph's Native Tree tab
Source: "{#BuildDir}\GongSolutions.WPF.DragDrop.dll";     DestDir: "{app}\CTR"; Flags: ignoreversion

; Resources — icons, sprites, licences
Source: "{#BuildDir}\Resources\*";  DestDir: "{app}\CTR\Resources"; Flags: ignoreversion recursesubdirs createallsubdirs

; (No sign-in helper and no MSAL native runtimes since 2026-12-08: the sign-in
; was removed, so nothing ships under SignIn\ or runtimes\.)

; -----------------------------------------------------------------------------
; Uninstall cleanup
; -----------------------------------------------------------------------------
; Auto-removes everything we installed. Also clean up the per-user config
; files written at runtime so an uninstall leaves no stragglers.
[UninstallDelete]
Type: files;       Name: "{app}\CTR\family_browser_config.json"
Type: files;       Name: "{app}\CTR\ctr_local_settings.json"
Type: dirifempty;  Name: "{app}\CTR\Resources\Web"
Type: dirifempty;  Name: "{app}\CTR\Resources\Sprites"
Type: dirifempty;  Name: "{app}\CTR\Resources\Icons"
Type: dirifempty;  Name: "{app}\CTR\Resources\Cad2Revit"
Type: dirifempty;  Name: "{app}\CTR\Resources\Licenses"
Type: dirifempty;  Name: "{app}\CTR\Resources"
Type: dirifempty;  Name: "{app}\CTR"

[Code]
// Upgrade from a build before the CTR rename (2026-12-08): the add-in lived in
// <app>\BIMaire with the manifest <app>\BIMaire.App.addin. Revit would load
// both manifests (same AddInId) and refuse one, so the old ones go. The
// per-install files the add-in writes at runtime come across first, under their
// CTR names; the add-in's own start-up migration (LegacyFileMigration) moves the
// per-user settings in %APPDATA% / %LOCALAPPDATA%.
procedure CopyIfMissing(const Src, Dst: String);
begin
  if FileExists(Src) and not FileExists(Dst) then
    CopyFile(Src, Dst, True);
end;

procedure MigrateLegacyInstall;
var
  OldDir, NewDir: String;
begin
  OldDir := ExpandConstant('{app}\BIMaire');
  NewDir := ExpandConstant('{app}\CTR');
  DeleteFile(ExpandConstant('{app}\BIMaire.App.addin'));
  if DirExists(OldDir) then
  begin
    ForceDirectories(NewDir);
    CopyIfMissing(OldDir + '\family_browser_config.json', NewDir + '\family_browser_config.json');
    CopyIfMissing(OldDir + '\bimaire_local_settings.json', NewDir + '\ctr_local_settings.json');
    CopyIfMissing(OldDir + '\admin.unlock', NewDir + '\admin.unlock');
    DelTree(OldDir, True, True, True);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    MigrateLegacyInstall;
end;

{ Light branding pass over the modern wizard: accent the welcome heading in the
  CT | Revit blue, set custom welcome copy, and draw a persistent footer (product
  + version + publisher) on every page. Purely cosmetic — never blocks setup. }
procedure InitializeWizard;
var
  Footer: TNewStaticText;
begin
  WizardForm.WelcomeLabel1.Font.Color := $00BC9700;   { #0097BC accent, as BGR }
  WizardForm.WelcomeLabel1.Font.Style := [fsBold];

  WizardForm.WelcomeLabel2.Caption :=
    'Native Revit tools for options, content, editing, and layout.' #13#13 +
    'Setup will install {#MyAppName} {#MyAppVersion} into your Revit ' +
    '{#RevitVersion} add-ins folder. No administrator rights are required.';

  Footer := TNewStaticText.Create(WizardForm);
  Footer.Parent := WizardForm;
  Footer.AutoSize := True;
  Footer.Caption := '{#MyAppName}  v{#MyAppVersion}     ·     {#MyAppPublisher}';
  Footer.Font.Color := clGray;
  Footer.Left := ScaleX(18);
  Footer.Top := WizardForm.CancelButton.Top + ScaleY(6);
end;
