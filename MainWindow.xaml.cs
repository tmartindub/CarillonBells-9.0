using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Carillon;

public partial class MainWindow : Window,INotifyPropertyChanged
{
    private readonly CarillonRuntime runtime;
    private readonly bool appearancePreview;
    private Song? selectedSong,editingSong;
    private string originalFingerprint="";
    private bool editSession,resumeSchedule,selecting,volumeUpdating;
    private ClockWindow? clock;
    private bool checkingDisplayScale;
    public ObservableCollection<Song> Songs { get; private set; } = [];
    public ObservableCollection<string> ScheduleRows { get; } = [];
    public Song? SelectedSong
    {
        get=>selectedSong;
        set
        {
            if(selecting||ReferenceEquals(value,selectedSong)) return;
            if(!ConfirmEdits()) { Dispatcher.BeginInvoke(()=>{ selecting=true; try { SongGrid.SetCurrentValue(DataGrid.SelectedItemProperty,selectedSong); } finally { selecting=false; } }); return; }
            selectedSong=value is null?null:Songs.FirstOrDefault(song=>song.Key==value.Key)??value; editingSong=selectedSong?.Clone(); originalFingerprint=editingSong?.Fingerprint??""; Notify(); Notify(nameof(EditingSong));
        }
    }
    public Song? EditingSong=>editingSong;
    public bool ScheduleVisible { get; private set; }
    public string Organization=>runtime.Setting("ORGANIZATION_NAME");
    public string TodayLabel=>$"{DateTime.Now:dddd, MM/dd/yyyy  h:mm:ss tt}";
    private ScheduledBell? NextSong=>runtime.ScheduleEnabled?runtime.Queue.FirstOrDefault():null;
    public string NextSongTiming
    {
        get
        {
            if (NextSong is not {} next) return "";
            return next.Song.Repeats>1
                ? $"×{Math.Min(next.Song.Repeats,5)}    {next.When:HH:mm:ss}"
                : $"{next.When:HH:mm:ss}";
        }
    }
    public string NextSongTitle=>NextSong?.Song.Title??(runtime.ScheduleEnabled?"No remaining songs":"Schedule paused");
    public string ScheduleCountLabel=>$"{runtime.FullDay(DateTime.Now).Count} today / {runtime.Queue.Count} queued";
    public string SilenceLabel=>runtime.SilenceLabel;
    public string PlayerTitle=>runtime.LastPlayed;
    public string LibraryLabel=>$"{Songs.Count} songs · {DataFormats.DurationText(TimeSpan.FromTicks(Songs.Sum(s=>DataFormats.Duration(s.Duration).Ticks)))}";
    public string UptimeLabel=>runtime.UptimeLabel;
    public string Footer=>$"v9.0 · {(runtime.Evaluation?"Evaluation":"Portable")}";
    public string Status=>runtime.Error.Length>0?runtime.Error:$"Songs played today: {runtime.PlayedToday}";
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([System.Runtime.CompilerServices.CallerMemberName]string? name=null)=>PropertyChanged?.Invoke(this,new(name));
    public MainWindow(CarillonRuntime runtime,bool appearancePreview=false)
    {
        this.runtime=runtime; this.appearancePreview=appearancePreview; InitializeComponent(); DataContext=this; LoadSongs();
        if(!appearancePreview) {runtime.Changed+=UpdateStatus;runtime.Audio.Changed+=UpdateVolume;}
        UpdateVolume(); UpdateStatus();
    }
    private void UpdateStatus()
    {
        if(!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(UpdateStatus); return; }
        foreach(var property in new[]{nameof(TodayLabel),nameof(NextSongTiming),nameof(NextSongTitle),nameof(ScheduleCountLabel),nameof(SilenceLabel),nameof(PlayerTitle),nameof(UptimeLabel),nameof(Status),nameof(Organization)}) Notify(property);
        ScheduleToggle.IsChecked=runtime.ScheduleEnabled;
        PlayerProgress.Maximum=Math.Max(1,runtime.Player.Duration.TotalSeconds); PlayerProgress.Value=runtime.Player.Position.TotalSeconds;
    }
    private void LoadSongs(string? key=null)
    {
        key??=selectedSong?.Key; var expansion=Descendants<Expander>(SongGrid).Where(x=>x.DataContext is CollectionViewGroup).ToDictionary(x=>((CollectionViewGroup)x.DataContext).Name.ToString()!,x=>x.IsExpanded);
        var scroll=Descendants<ScrollViewer>(SongGrid).FirstOrDefault(); var offset=scroll?.VerticalOffset??0;
        selecting=true;
        try
        {
            // Bind a complete snapshot so grouped containers and columns rebuild together.
            Songs=new(runtime.Songs); Notify(nameof(Songs));
            var view=CollectionViewSource.GetDefaultView(SongGrid.ItemsSource);
            if(view is not null) view.Filter=item=>item is Song song&&(song.Title.Contains(SearchBox.Text,StringComparison.OrdinalIgnoreCase)||song.Group.Contains(SearchBox.Text,StringComparison.OrdinalIgnoreCase));
        }
        finally { selecting=false; }
        selectedSong=Songs.FirstOrDefault(s=>s.Key==key)??Songs.FirstOrDefault();
        editingSong=selectedSong?.Clone(); originalFingerprint=editingSong?.Fingerprint??"";
        Notify(nameof(SelectedSong)); Notify(nameof(EditingSong)); Notify(nameof(PlayerTitle)); Notify(nameof(LibraryLabel));
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,new Action(()=>{ selecting=true; try { SongGrid.SetCurrentValue(DataGrid.SelectedItemProperty,selectedSong); } finally { selecting=false; } foreach(var group in Descendants<Expander>(SongGrid)) if(group.DataContext is CollectionViewGroup data&&expansion.TryGetValue(data.Name.ToString()!,out var open)) group.IsExpanded=open; Descendants<ScrollViewer>(SongGrid).FirstOrDefault()?.ScrollToVerticalOffset(offset); }));
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++) { var child=VisualTreeHelper.GetChild(root,i); if(child is T match) yield return match; foreach(var nested in Descendants<T>(child)) yield return nested; }
    }
    private bool Dirty=>EditingSong is not null&&EditingSong.Fingerprint!=originalFingerprint;
    private void BeginEdit(object sender,KeyboardFocusChangedEventArgs e)
    {
        if(editSession||EditingSong is null) return; editSession=true; resumeSchedule=runtime.ScheduleEnabled;
        if(resumeSchedule&&!appearancePreview) runtime.SetSchedule(false,"song maintenance");
    }
    private void EndEdit()
    {
        var restore=editSession; var enabled=resumeSchedule; editSession=false; resumeSchedule=false;
        if(restore&&runtime.ScheduleEnabled!=enabled) runtime.SetSchedule(enabled,"song maintenance ended; previous state restored");
    }
    private bool Save()
    {
        if(EditingSong is null||SelectedSong is null) { EndEdit(); return true; }
        try { foreach(var box in Descendants<TextBox>(this)) { var binding=box.GetBindingExpression(TextBox.TextProperty);binding?.UpdateSource();if(Validation.GetHasError(box))throw new ArgumentException("Correct the invalid field before saving."); } EditingSong.Validate(); runtime.Repository.SaveSong(EditingSong,SelectedSong); originalFingerprint=EditingSong.Fingerprint; var key=EditingSong.Key; runtime.Reload(); if(!editSession&&runtime.ScheduleEnabled) runtime.Rebuild(DateTime.Now); EndEdit(); LoadSongs(key); return true; }
        catch(Exception error) { MessageBox.Show(this,error.Message,"Cannot save song"); return false; }
    }
    private bool ConfirmEdits()
    {
        if(!Dirty) { EndEdit(); return true; }
        var answer=MessageBox.Show(this,"Save changes to this song?","Pending changes",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
        if(answer==MessageBoxResult.Cancel) return false; if(answer==MessageBoxResult.Yes) return Save();
        editingSong=selectedSong?.Clone(); originalFingerprint=editingSong?.Fingerprint??""; EndEdit(); return true;
    }
    private void SaveClick(object sender,RoutedEventArgs e)=>Save();
    private void CancelClick(object sender,RoutedEventArgs e) { editingSong=selectedSong?.Clone(); originalFingerprint=editingSong?.Fingerprint??""; Notify(nameof(EditingSong)); EndEdit(); }
    private void ToggleSchedule(object sender,RoutedEventArgs e)
    {
        var enabled=ScheduleToggle.IsChecked==true;
        if(!ConfirmEdits()) { UpdateStatus(); return; }
        try { runtime.SetSchedule(enabled); LoadSongs(); } catch(Exception error) { ShowError(error); }
    }
    private void SearchChanged(object sender,TextChangedEventArgs e)
    {
        if(SongGrid is null) return;
        var text=SearchBox.Text; var view=CollectionViewSource.GetDefaultView(SongGrid.ItemsSource);
        if(view is not null) view.Filter=item=>item is Song song&&(song.Title.Contains(text,StringComparison.OrdinalIgnoreCase)||song.Group.Contains(text,StringComparison.OrdinalIgnoreCase));
    }
    private void ClearSearchClick(object sender,RoutedEventArgs e)
    {
        var song=SelectedSong; SearchBox.Clear();
        if(song is not null) SongGrid.SetCurrentValue(DataGrid.SelectedItemProperty,song);
        SearchBox.Focus();
    }
    private void ExpandClick(object sender,RoutedEventArgs e) { foreach(var expander in Descendants<Expander>(SongGrid)) expander.IsExpanded=true; }
    private void CollapseClick(object sender,RoutedEventArgs e) { foreach(var expander in Descendants<Expander>(SongGrid)) expander.IsExpanded=false; }
    private void NavigateClick(object sender,RoutedEventArgs e)
    {
        var visible=SongGrid.Items.OfType<Song>().ToList(); if(visible.Count==0) return; var index=Math.Max(0,visible.IndexOf(SelectedSong!));
        index=((Button)sender).Tag?.ToString() switch {"First"=>0,"Last"=>visible.Count-1,"Prior"=>Math.Max(0,index-1),_=>Math.Min(visible.Count-1,index+1)};
        SelectedSong=visible[index]; SongGrid.ScrollIntoView(SelectedSong);
    }
    private async void AddClick(object sender,RoutedEventArgs e)
    {
        if(!ConfirmEdits()) return; var dialog=new OpenFileDialog {Filter="MP3 / WAV audio|*.mp3;*.wav",Multiselect=true,Title="Add music files"}; if(dialog.ShowDialog(this)!=true) return;
        var enabled=runtime.ScheduleEnabled; runtime.SetSchedule(false,"adding songs");
        try { foreach(var path in dialog.FileNames) { var relative=Path.GetRelativePath(runtime.BaseDirectory,path); if(!DataFormats.PortablePath(runtime.BaseDirectory,relative).Equals(Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Copy music into this portable application folder before adding it."); var duration=await Task.Run(()=>AudioPlayback.ReadDuration(path)); var song=new Song {Path=".\\"+relative,Duration=DataFormats.DurationText(duration),From=DateTime.Today,To=DateTime.Today.AddYears(1)}; runtime.Repository.SaveSong(song); } }
        catch(Exception error) { ShowError(error); }
        finally { try { if(enabled) runtime.SetSchedule(true,"adding songs ended; previous state restored"); else runtime.Reload(); LoadSongs(); } catch(Exception error) { ShowError(error); } }
    }
    private void DeleteClick(object sender,RoutedEventArgs e)
    {
        if(!ConfirmEdits()||SelectedSong is null) return;
        if(MessageBox.Show(this,"Delete "+SelectedSong.Title+" from the playlist? The audio file is kept.","Delete song",MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
        var index=Songs.IndexOf(SelectedSong); var key=SelectedSong.Key; var enabled=runtime.ScheduleEnabled; runtime.SetSchedule(false,"deleting a song");
        try { runtime.Repository.DeleteSong(SelectedSong); key=null; } catch(Exception error) { ShowError(error); }
        finally { try { if(enabled) runtime.SetSchedule(true,"deleting a song ended; previous state restored"); else runtime.Reload(); LoadSongs(key??runtime.Songs.ElementAtOrDefault(Math.Min(index,runtime.Songs.Count-1))?.Key); } catch(Exception error) { ShowError(error); } }
    }
    private void PlayClick(object sender,RoutedEventArgs e) { if(SelectedSong is null) return; try { runtime.Play(SelectedSong); } catch(Exception error) { ShowError(error); } }
    private void SongDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left||sender is not DataGridRow {Item:Song song}) return;
        SelectedSong=song; if(SelectedSong?.Key!=song.Key) return;
        e.Handled=true; PlayClick(sender,e);
    }
    private void PauseClick(object sender,RoutedEventArgs e)=>runtime.Player.PauseResume();
    private void StopClick(object sender,RoutedEventArgs e)=>runtime.Player.Stop();
    private void UpdateVolume() { volumeUpdating=true; VolumeSlider.Value=runtime.Audio.Volume*100; VolumeSlider.IsEnabled=!runtime.Audio.Muted; MuteButton.Content=runtime.Audio.Muted?"Unmute":"Mute"; volumeUpdating=false; }
    private void VolumeChanged(object sender,RoutedPropertyChangedEventArgs<double> e) { if(!volumeUpdating&&runtime is not null) runtime.Audio.Volume=(float)(e.NewValue/100); }
    private void MuteClick(object sender,RoutedEventArgs e)=>runtime.Audio.ToggleManualMute();
    internal void ScheduleClick(object sender,RoutedEventArgs e)
    {
        ScheduleVisible=!ScheduleVisible; ScheduleRows.Clear();
        if(ScheduleVisible) { ScheduleRows.Add("FULL DAY"); foreach(var bell in runtime.FullDay(DateTime.Now)) ScheduleRows.Add(bell.ToString()); ScheduleRows.Add("REMAINING QUEUE"); foreach(var bell in runtime.Queue.Where(b=>b.When>=DateTime.Now)) ScheduleRows.Add(bell.ToString()); foreach(var rule in runtime.Rules) foreach(var day in new[]{DateTime.Today.AddDays(-1),DateTime.Today}) if(rule.Occurrence(day) is {} occurrence&&occurrence.End>DateTime.Now) ScheduleRows.Add($"Silence {occurrence.Start:MM/dd/yyyy h:mm tt} – {occurrence.End:MM/dd/yyyy h:mm tt} / {rule.Purpose}"); }
        Notify(nameof(ScheduleVisible));
    }
    private void AdminClick(object sender,RoutedEventArgs e)
    {
        if(!ConfirmEdits()) return; var page=((Button)sender).Tag?.ToString()??"System"; var pauses=page is not ("Themes" or "ClockHands" or "Fonts"); var enabled=runtime.ScheduleEnabled; var key=selectedSong?.Key;
        if(pauses) runtime.SetSchedule(false,page switch {"Groups"=>"Groups maintenance","Random"=>"random music maintenance","Silence"=>"silence-window maintenance","Email"=>"email/report maintenance","Database"=>"database maintenance",_=>"System maintenance"});
        AdministrationWindow? administration=null;
        try { administration=new AdministrationWindow(runtime,page){Owner=this};administration.ShowDialog(); }
        catch(Exception error) { ShowError(error); }
        finally { if(pauses||administration?.RequiresScheduleResume==true) { try { if(enabled) runtime.SetSchedule(true,"administration closed; previous state restored"); else runtime.Reload(); LoadSongs(key); } catch(Exception error) { ShowError(error); } } }
    }
    private void ClockClick(object sender,RoutedEventArgs e) { if(clock is null) { clock=new ClockWindow(); clock.Closed+=(_,_)=>clock=null; clock.Show(); } else clock.Activate(); }
    private void LogClick(object sender,RoutedEventArgs e)=>new LogWindow(runtime.Log){Owner=this}.Show();
    private void HelpClick(object sender,RoutedEventArgs e)
    {
        try
        {
#if CARILLON_SINGLE_EXE
            var assembly=typeof(MainWindow).Assembly;
            const string prefix="Carillon.Help/";
            var helpFolder=Path.Combine(Path.GetTempPath(),"CarillonBells","help-"+typeof(MainWindow).Module.ModuleVersionId.ToString("N"));
            foreach(var name in assembly.GetManifestResourceNames().Where(name=>name.StartsWith(prefix,StringComparison.Ordinal)))
            {
                var target=Path.Combine(helpFolder,name[prefix.Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var content=assembly.GetManifestResourceStream(name)!;
                using var file=File.Create(target);
                content.CopyTo(file);
            }
#else
            var helpFolder=Path.Combine(runtime.BaseDirectory,"help");
#endif
            Process.Start(new ProcessStartInfo(Path.Combine(helpFolder,"index.html")) {UseShellExecute=true});
        }
        catch(Exception error) { ShowError(error); }
    }
    private void ExitClick(object sender,RoutedEventArgs e)=>Close();
    private async void DisplayScaleChanged(object sender,DpiChangedEventArgs e)
    {
        if(appearancePreview||checkingDisplayScale||!IsLoaded) return;
        checkingDisplayScale=true;
        try
        {
            await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.Render);
            if(!IsLoaded) return;
            if(ThemeManager.LoadFonts(runtime,"display scaling change") is {} notice) MessageBox.Show(this,notice,"Font settings",MessageBoxButton.OK,MessageBoxImage.Information);
        }
        finally {checkingDisplayScale=false;}
    }
    private void ShowError(Exception error) { runtime.Fail(error.Message); MessageBox.Show(this,error.Message,"Carillon"); }
    private void WindowClosing(object? sender,CancelEventArgs e) { if(appearancePreview) return; if(!ConfirmEdits()) { e.Cancel=true; return; } clock?.Close(); runtime.Changed-=UpdateStatus; runtime.Audio.Changed-=UpdateVolume; runtime.Dispose(); }
}
