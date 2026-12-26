using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Resurgence.Launcher;

/// <summary>"Are you sure you want to close the launcher and the game?": Yes stays disabled for <see cref="Delay"/> with its countdown in the label, No is the default, Escape and the × answer No. The clock is the seam: a test hands in its own. A window of its own because a message box cannot disable a button; the delay keeps a double click, Enter or Space from closing the game by accident.</summary>
public partial class CloseDialog : Window
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    readonly Func<TimeSpan> elapsed;
    readonly DispatcherTimer timer;

    /// <param name="elapsed">Time since the dialog appeared; null: a stopwatch that starts when it is drawn.</param>
    public CloseDialog(Func<TimeSpan>? elapsed = null)
    {
        var watch = new Stopwatch();
        ContentRendered += (_, _) => watch.Start();
        this.elapsed = elapsed ?? (() => watch.Elapsed);
        InitializeComponent();
        Title = Texts.S("App.Name");
        Question.Text = Texts.S("Launcher.CloseQuestion");
        No.Content = Texts.S("Alert.No");
        timer = new(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (_, _) => Tick(), Dispatcher);
        Closed += (_, _) => timer.Stop();
        Tick();
    }

    /// <summary>Seconds still to wait, rounded up: 3, 2, 1, then 0.</summary>
    public static int Remaining(TimeSpan elapsed) => Math.Max(0, (int)Math.Ceiling((Delay - elapsed).TotalSeconds));

    /// <summary>Updates Yes ("Yes (3)" … "Yes") and enables it once the delay is over.</summary>
    public void Tick()
    {
        var left = Remaining(elapsed());
        Yes.Content = left > 0 ? $"{Texts.S("Alert.Yes")} ({left})" : Texts.S("Alert.Yes");
        Yes.IsEnabled = left == 0;
        if (left == 0) timer.Stop();
    }

    /// <summary>Whether Yes can be pressed (mouse, Enter and Space all need it enabled).</summary>
    public bool YesEnabled => Yes.IsEnabled;

    /// <summary>The Yes button's label.</summary>
    public string YesLabel => (string)Yes.Content;

    void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;
}
