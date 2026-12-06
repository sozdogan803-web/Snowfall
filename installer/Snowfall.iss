; Snowfall installer (Inno Setup 6.7+). Build with build.ps1, which publishes the app into publish\, draws art\ and
; passes the version from Snowfall.csproj.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define Repo "https://github.com/sozdogan803-web/Snowfall"

[Setup]
AppId={{BF9C1BCE-EFDD-4391-8C7D-F788C78D5E77}
AppName=Snowfall
AppVersion={#AppVersion}
AppPublisher=Snowfall contributors
AppPublisherURL={#Repo}
AppSupportURL={#Repo}/issues
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\Snowfall
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
WizardSizePercent=150
WizardImageFile=art\wizard.bmp
WizardSmallImageFile=art\small.bmp
SetupIconFile=..\Snowfall\Assets\Snowfall.ico
UninstallDisplayIcon={app}\Snowfall.exe
UninstallDisplayName=Snowfall
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Output
OutputBaseFilename=Snowfall-Setup-{#AppVersion}

[Tasks]
Name: "autostart"; Description: "Start Snowfall when I sign in (hidden in the notification area, no UAC prompt)"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Slides first: with solid compression, ExtractTemporaryFile is only quick for files at the start of the archive.
Source: "art\slide*.bmp"; Flags: dontcopy
Source: "publish\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Snowfall"; Filename: "{app}\Snowfall.exe"
Name: "{autodesktop}\Snowfall"; Filename: "{app}\Snowfall.exe"; Tasks: desktopicon

[Run]
; The app writes the logon task itself (as XML, so Windows doesn't stop it after 3 days), and --autostart off only
; removes a task that points at this copy.
Filename: "{app}\Snowfall.exe"; Parameters: "--autostart on"; Tasks: autostart; Flags: runhidden waituntilterminated
Filename: "{app}\Snowfall.exe"; Parameters: "--autostart off"; Tasks: not autostart; Flags: runhidden waituntilterminated
Filename: "https://pawnio.eu/"; Description: "Get PawnIO from pawnio.eu (Snowfall needs this driver for fan control)"; Check: not PawnIOInstalled; Flags: shellexec postinstall runasoriginaluser skipifsilent
Filename: "{app}\Snowfall.exe"; Description: "Start Snowfall now"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\Snowfall.exe"; Parameters: "--autostart off"; RunOnceId: "RemoveAutostart"; Flags: runhidden waituntilterminated

[Code]
const
  SlideCount = 8;
  SlideMs = 4500;
  EVENT_MODIFY_STATE = $0002;

var
  TourPage: TWizardPage;
  Slide: TBitmapImage;
  SlidePrev, SlideNext: TNewButton;
  SlideLabel: TNewStaticText;
  SlideIndex: Integer;
  SlideTimer: LongWord;

function SetTimer(Wnd: HWND; IdEvent, Elapse, TimerFunc: LongWord): LongWord; external 'SetTimer@user32.dll stdcall';
function KillTimer(Wnd: HWND; IdEvent: LongWord): BOOL; external 'KillTimer@user32.dll stdcall';
function OpenEvent(Access: LongWord; Inherit: BOOL; Name: String): THandle; external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): BOOL; external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

{ Asks a running Snowfall to quit the proper way (it hands the fans back to the BIOS) and waits up to 15 s. }
procedure QuitSnowfall;
var
  Ev: THandle;
  I: Integer;
begin
  Ev := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\Snowfall.Quit');
  if Ev = 0 then Exit;
  SetEvent(Ev);
  CloseHandle(Ev);
  for I := 1 to 60 do
  begin
    if not CheckForMutexes('Local\Snowfall.SingleInstance') then
    begin
      Sleep(1000); { it releases the mutex just before the process exits; let go of its files }
      Exit;
    end;
    Sleep(250);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  QuitSnowfall;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then QuitSnowfall;
end;

{ ---- the warning }

procedure AddText(Page: TWizardPage; var Top: Integer; Text: String; Size: Integer; Bold: Boolean; Color: TColor; Gap: Integer);
var
  L: TNewStaticText;
begin
  L := TNewStaticText.Create(Page);
  L.Parent := Page.Surface;
  L.AutoSize := True;
  L.WordWrap := True;
  L.Width := Page.SurfaceWidth;
  L.Font.Size := Size;
  if Bold then L.Font.Style := [fsBold];
  L.Font.Color := Color;
  L.Caption := Text;
  L.Top := Top;
  Top := Top + L.Height + ScaleY(Gap);
end;

procedure CreateWarningPage;
var
  Page: TWizardPage;
  Top: Integer;
begin
  Page := CreateCustomPage(wpWelcome, 'Before you continue', 'Please read this. It matters.');
  Top := 0;
  AddText(Page, Top, 'WARNING', 28, True, $1C1CD0, 4);
  AddText(Page, Top, 'Only continue if you wish to use good software.', 15, True, $1C1CD0, 16);
  AddText(Page, Top,
    'Snowfall is small, fast and open source. It installs no background services, no updater, no "ecosystem" ' +
    'and no dashboard you never asked for. Quit it and it stays quit. It will not fight you for your own fans.', 10, False, clWindowText, 10);
  AddText(Page, Top,
    'It does replace MSI Center''s fan and RGB control, and the two fight over the hardware if both run. ' +
    'If you would rather keep MSI Center, click Cancel now. Otherwise, click Next.', 10, False, clWindowText, 0);
end;

{ ---- the slideshow: shown while files copy, then again on a tour page before Finish }

procedure ShowSlide(I: Integer);
begin
  SlideIndex := (I + SlideCount) mod SlideCount;
  Slide.Bitmap.LoadFromFile(ExpandConstant('{tmp}\slide' + IntToStr(SlideIndex + 1) + '.bmp'));
  SlideLabel.Caption := IntToStr(SlideIndex + 1) + ' / ' + IntToStr(SlideCount);
end;

procedure SlideTick(Wnd: HWND; Msg, IdEvent, Time: LongWord);
begin
  ShowSlide(SlideIndex + 1);
end;

procedure StopSlides;
begin
  if SlideTimer <> 0 then KillTimer(0, SlideTimer);
  SlideTimer := 0;
end;

procedure StartSlides;
begin
  StopSlides;
  SlideTimer := SetTimer(0, 0, SlideMs, CreateCallback(@SlideTick));
end;

procedure SlidePrevClick(Sender: TObject); begin ShowSlide(SlideIndex - 1); StartSlides; end;
procedure SlideNextClick(Sender: TObject); begin ShowSlide(SlideIndex + 1); StartSlides; end;

{ Moves the slideshow onto Parent below Top, as large as fits at the slides' 1200x630 shape. }
procedure PlaceSlides(Parent: TWinControl; Top: Integer);
var
  W, H, Bottom: Integer;
begin
  Slide.Parent := Parent;
  SlidePrev.Parent := Parent;
  SlideNext.Parent := Parent;
  SlideLabel.Parent := Parent;
  W := Parent.ClientWidth;
  H := Parent.ClientHeight - Top - SlidePrev.Height - ScaleY(6);
  if W * 630 div 1200 > H then W := H * 1200 div 630 else H := W * 630 div 1200;
  Slide.SetBounds((Parent.ClientWidth - W) div 2, Top, W, H);
  Bottom := Top + H + ScaleY(6);
  SlideLabel.Top := Bottom + (SlidePrev.Height - SlideLabel.Height) div 2;
  SlideLabel.Left := (Parent.ClientWidth - SlideLabel.Width) div 2;
  SlidePrev.SetBounds(SlideLabel.Left - ScaleX(12) - SlidePrev.Width, Bottom, SlidePrev.Width, SlidePrev.Height);
  SlideNext.SetBounds(SlideLabel.Left + SlideLabel.Width + ScaleX(12), Bottom, SlidePrev.Width, SlidePrev.Height);
end;

function NewArrow(Caption: String; OnClick: TNotifyEvent): TNewButton;
begin
  Result := TNewButton.Create(WizardForm);
  Result.Caption := Caption;
  Result.Width := ScaleX(36);
  Result.Height := WizardForm.NextButton.Height;
  Result.OnClick := OnClick;
end;

procedure InitializeWizard;
var
  I: Integer;
begin
  CreateWarningPage;
  TourPage := CreateCustomPage(wpInfoAfter, 'Welcome to Snowfall', 'A quick look at what it does. Use the arrows, or just wait.');
  for I := 1 to SlideCount do ExtractTemporaryFile('slide' + IntToStr(I) + '.bmp');
  Slide := TBitmapImage.Create(WizardForm);
  Slide.Stretch := True;
  SlideLabel := TNewStaticText.Create(WizardForm);
  SlideLabel.AutoSize := True;
  SlideLabel.Caption := '8 / 8';
  SlidePrev := NewArrow('<', @SlidePrevClick);
  SlideNext := NewArrow('>', @SlideNextClick);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpInstalling then
  begin
    PlaceSlides(WizardForm.InstallingPage, WizardForm.ProgressGauge.Top + WizardForm.ProgressGauge.Height + ScaleY(14));
    ShowSlide(0);
    StartSlides;
  end
  else if CurPageID = TourPage.ID then
  begin
    PlaceSlides(TourPage.Surface, 0);
    ShowSlide(0);
    StartSlides;
  end
  else StopSlides;
end;

procedure DeinitializeSetup;
begin
  StopSlides;
end;
