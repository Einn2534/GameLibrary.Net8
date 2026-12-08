using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
namespace ProbeGame;
public partial class App:Application
{
 readonly MediaPlayer audio=new();
 protected override void OnStartup(StartupEventArgs e)
 {
  base.OnStartup(e);var stack=new StackPanel{Margin=new Thickness(35)};int score=0;
  stack.Children.Add(new TextBlock{Text="GameLibrary 起動・音量・セーブ試験用ゲーム",FontSize=18});
  var counter=new TextBlock{Text="スコア 0",Margin=new Thickness(0,20,0,20)};stack.Children.Add(counter);
  var hit=new Button{Content="ターゲットをクリック",Height=60};hit.Click+=(_,_)=>{counter.Text="スコア "+ ++score;Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,"save"));File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"save","slot.sav"),score.ToString());};stack.Children.Add(hit);
  var w=new Window{Title="GameLibrary Probe Game",Width=580,Height=260,Content=stack};w.Closed+=(_,_)=>audio.Close();w.Show();
  var sound=Path.Combine(AppContext.BaseDirectory,"tone.wav");if(File.Exists(sound)){audio.Open(new Uri(sound));audio.Volume=.15;audio.MediaEnded+=(_,_)=>{audio.Position=TimeSpan.Zero;audio.Play();};audio.Play();}
 }
}
