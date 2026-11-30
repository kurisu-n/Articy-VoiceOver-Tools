using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace Kurisu.VoiceOverTools
{
    /// <summary>
    /// Progress for a long run of asset changes. Shown without blocking, since the work runs on articy's
    /// own thread; every update repaints the window at once, so it moves while articy is busy.
    /// </summary>
    public partial class BatchProgressWindow : Window
    {
        private bool _allowClose;

        public BatchProgressWindow()
        {
            InitializeComponent();
        }

        /// <summary>True once the user asked to stop. The run checks it between batches.</summary>
        public bool StopRequested { get; private set; }

        /// <summary>Shows the window over the active window, which is a plugin dialog when one is open.</summary>
        public static BatchProgressWindow Open(string aTitle)
        {
            var window = new BatchProgressWindow { Title = aTitle };
            var app = Application.Current;
            Window owner = null;
            if (app != null)
            {
                foreach (Window w in app.Windows)
                    if (w.IsActive && w.IsVisible) { owner = w; break; }
                owner ??= app.MainWindow;
            }
            if (owner != null && owner.IsVisible)
                window.Owner = owner;
            window.Show();
            window.Repaint();
            return window;
        }

        /// <summary>Updates every line and the bar, then repaints.</summary>
        /// <param name="aPhase">What is happening, in a few words.</param>
        /// <param name="aDone">Items finished so far.</param>
        /// <param name="aTotal">Items in the whole run.</param>
        /// <param name="aDetail">A secondary line, such as the batch number and timing, or null.</param>
        public void Report(string aPhase, double aDone, int aTotal, string aDetail)
        {
            PhaseText.Text = aPhase;
            Bar.Value = aTotal > 0 ? Math.Min(1, aDone / aTotal) : 0;
            CountText.Text = aTotal > 0 ? $"{(int)aDone} of {aTotal}" : "";
            DetailText.Text = aDetail ?? "";
            Repaint();
        }

        /// <summary>Closes the window for good.</summary>
        public void Finish()
        {
            _allowClose = true;
            Close();
        }

        // Render priority runs the pending layout and paint but not queued input, so a click cannot
        // re-enter the plugin halfway through a batch. The Stop click is read between batches instead.
        private void Repaint()
        {
            try { Dispatcher.Invoke(() => { }, DispatcherPriority.Render); }
            catch { /* a failed repaint only delays the next frame */ }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopRequested = true;
            StopButton.IsEnabled = false;
            StopButton.Content = "Stopping...";
        }

        // The window closes when the run ends. Closing it early only asks the run to stop.
        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                StopButton_Click(this, null);
            }
            base.OnClosing(e);
        }
    }
}
