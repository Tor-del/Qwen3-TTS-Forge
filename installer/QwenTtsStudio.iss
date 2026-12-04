#ifndef PublishDir
  #error "Use Build-Installer.ps1 to prepare the WinUI payload."
#endif

[Setup]
AppId={{00B0178B-5265-4AEB-9B5E-8774631E4F6A}
AppName=Qwen3 TTS Forge
AppVersion=1.9.10
AppPublisher=Tor-del
AppPublisherURL=https://github.com/Tor-del/Qwen3-TTS-Forge
AppUpdatesURL=https://github.com/Tor-del/Qwen3-TTS-Forge/releases/latest
DefaultDirName={localappdata}\Programs\Qwen3 TTS Forge
DefaultGroupName=Qwen3 TTS Forge
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=Qwen3TtsForge-Setup-x64
ChangesAssociations=yes
Compression=lzma2
SolidCompression=yes
SetupLogging=yes
; Replace the old bootstrap install's unconditional runtime cleanup on upgrade.
UninstallLogMode=overwrite
SetupIconFile=..\Studio\Assets\QwenTtsStudio.ico
UninstallDisplayIcon={app}\Qwen3TtsForge.exe

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.Desktop=Создать ярлык на рабочем столе
russian.Launch=Запустить Qwen3 TTS Forge
russian.RemoveEngine=Удалить Python, PyTorch, FFmpeg и временные файлы, загруженные студией в её собственную папку?
russian.RemoveModels=Удалить модели Qwen3-TTS, загруженные студией в её собственную папку?
russian.RemoveLegacyEngine=Удалить локальный движок, загруженный предыдущей версией установщика?
russian.RemoveLegacyModels=Удалить модели, загруженные предыдущей версией установщика?
english.Desktop=Create a desktop shortcut
english.Launch=Launch Qwen3 TTS Forge
english.RemoveEngine=Delete Python, PyTorch, FFmpeg, and temporary files downloaded into the studio's own folder?
english.RemoveModels=Delete Qwen3-TTS models downloaded into the studio's own folder?
english.RemoveLegacyEngine=Delete the local engine downloaded by the previous installer?
english.RemoveLegacyModels=Delete the models downloaded by the previous installer?

[Tasks]
Name: "desktopicon"; Description: "{cm:Desktop}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\backend\*.py"; DestDir: "{app}\backend"; Flags: ignoreversion
Source: "..\backend\Install-Runtime.ps1"; DestDir: "{app}\backend"; Flags: ignoreversion
Source: "..\backend\requirements.txt"; DestDir: "{app}\backend"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Qwen3 TTS Forge"; Filename: "{app}\Qwen3TtsForge.exe"
Name: "{autodesktop}\Qwen3 TTS Forge"; Filename: "{app}\Qwen3TtsForge.exe"; Tasks: desktopicon

[INI]
Filename: "{app}\studio.ini"; Section: "App"; Key: "Language"; String: "ru-RU"; Languages: russian; Flags: createkeyifdoesntexist uninsdeleteentry uninsdeletesectionifempty
Filename: "{app}\studio.ini"; Section: "App"; Key: "Language"; String: "en-US"; Languages: english; Flags: createkeyifdoesntexist uninsdeleteentry uninsdeletesectionifempty

[Registry]
Root: HKA; Subkey: "Software\Classes\.q3fv"; ValueType: string; ValueData: "Qwen3TtsForge.Voice"; Flags: createvalueifdoesntexist uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\Classes\.q3fp"; ValueType: string; ValueData: "Qwen3TtsForge.Project"; Flags: createvalueifdoesntexist uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\Classes\.q3fv\OpenWithProgids"; ValueType: string; ValueName: "Qwen3TtsForge.Voice"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\Classes\.q3fp\OpenWithProgids"; ValueType: string; ValueName: "Qwen3TtsForge.Project"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Voice"; ValueType: string; ValueData: "Qwen3 TTS Forge Voice"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Voice\DefaultIcon"; ValueType: string; ValueData: "{app}\Assets\ForgeVoice.ico,0"
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Voice\shell\open\command"; ValueType: string; ValueData: """{app}\Qwen3TtsForge.exe"" ""%1"""
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Project"; ValueType: string; ValueData: "Qwen3 TTS Forge Project"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Project\DefaultIcon"; ValueType: string; ValueData: "{app}\Assets\ForgeProject.ico,0"
Root: HKA; Subkey: "Software\Classes\Qwen3TtsForge.Project\shell\open\command"; ValueType: string; ValueData: """{app}\Qwen3TtsForge.exe"" ""%1"""

[Run]
; Let the existing desktop shell launch Studio without inheriting Setup's RedirectionGuard.
Filename: "{win}\explorer.exe"; Parameters: """{app}\Qwen3TtsForge.exe"""; Description: "{cm:Launch}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\.runtime"
Type: filesandordirs; Name: "{app}\backend\__pycache__"
Type: files; Name: "{app}\studio-data\model-path.txt"
Type: files; Name: "{app}\studio-data\model-path.txt.pending"
Type: files; Name: "{app}\studio-data\python-path.txt"

[Code]
function GetFileAttributes(const Path: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function RegularDirectory(const Path: String): Boolean;
var Attributes: LongWord;
begin
  Attributes := GetFileAttributes(Path);
  Result := (Attributes <> $FFFFFFFF) and ((Attributes and $410) = $10);
end;

function ConfirmCleanup(const Folder, Question: String): Boolean;
begin
  Result := MsgBox(CustomMessage(Question) + #13#10 + Folder, mbConfirmation,
    MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure DeleteLocalFolder(const Folder: String);
begin
  if RegularDirectory(Folder) then
    if not DelTree(Folder, True, True, True) then
      Log('Could not remove all locally downloaded files from ' + Folder);
end;

procedure OfferCleanup(const Folder, Question: String);
begin
  if RegularDirectory(Folder) and FileExists(Folder + '\.qwen-managed') and
    ConfirmCleanup(Folder, Question) then
    DeleteLocalFolder(Folder);
end;

procedure OfferLegacyEngine(const Runtime: String);
var
  Lines: TArrayOfString;
  I: Integer;
begin
  if not RegularDirectory(Runtime) or not RegularDirectory(Runtime + '\venv') or
    not LoadStringsFromFile(Runtime + '\venv\pyvenv.cfg', Lines) then
    Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if CompareText(Trim(Lines[I]), 'home = ' + Runtime + '\python-bin\python') = 0 then begin
      if ConfirmCleanup(Runtime, 'RemoveLegacyEngine') then begin
        DeleteLocalFolder(Runtime + '\venv');
        DeleteLocalFolder(Runtime + '\python-bin');
        DeleteLocalFolder(Runtime + '\ffmpeg-9.1-essentials_build');
        DeleteLocalFolder(Runtime + '\uv-0.13.5');
        DeleteLocalFolder(Runtime + '\uv-cache');
        DeleteLocalFolder(Runtime + '\downloads');
        DeleteLocalFolder(Runtime + '\xet');
        RemoveDir(Runtime);
      end;
      Exit;
    end;
end;

function LegacyCheckpoint(const Folder, Revision: String): Boolean;
var
  Marker: AnsiString;
begin
  Result := RegularDirectory(Folder) and LoadStringFromFile(Folder + '\.installed-revision', Marker)
    and (Trim(String(Marker)) = Revision);
end;

procedure OfferLegacyModels(const Cache: String);
var
  Custom, Design, Base: String;
  HasCustom, HasDesign, HasBase: Boolean;
begin
  if not RegularDirectory(Cache) or not RegularDirectory(Cache + '\checkpoints') then
    Exit;
  Custom := Cache + '\checkpoints\Qwen3-TTS-12Hz-1.7B-CustomVoice';
  Design := Cache + '\checkpoints\Qwen3-TTS-12Hz-1.7B-VoiceDesign';
  Base := Cache + '\checkpoints\Qwen3-TTS-12Hz-1.7B-Base';
  HasCustom := LegacyCheckpoint(Custom, '0c0e3051f131929182e2c023b9537f8b1c68adfe');
  HasDesign := LegacyCheckpoint(Design, '5ecdb67327fd37bb2e042aab12ff7391903235d3');
  HasBase := LegacyCheckpoint(Base, 'fd4b254389122332181a7c3db7f27e918eec64e3');
  if (HasCustom or HasDesign or HasBase) and ConfirmCleanup(Cache + '\checkpoints', 'RemoveLegacyModels') then begin
    if HasCustom then DeleteLocalFolder(Custom);
    if HasDesign then DeleteLocalFolder(Design);
    if HasBase then DeleteLocalFolder(Base);
    RemoveDir(Cache + '\checkpoints');
    RemoveDir(Cache);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Data: String;
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then
    Exit;
  Data := ExpandConstant('{app}\studio-data');
  if RegularDirectory(Data) then begin
    OfferCleanup(Data + '\engine', 'RemoveEngine');
    OfferCleanup(Data + '\models', 'RemoveModels');
    RemoveDir(Data);
  end;
  OfferLegacyEngine(ExpandConstant('{app}\runtime'));
  OfferLegacyModels(ExpandConstant('{app}\.models'));
end;
