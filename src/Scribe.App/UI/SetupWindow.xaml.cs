using System.Windows;
using Scribe.App.Speech;

namespace Scribe.App.UI;

/// <summary>
/// First start without a speech model: shows the download, unpacking and checking, offers
/// "Try again" on failure. Scribe cannot work without the model, so the only way out other
/// than success is quitting.
/// </summary>
internal partial class SetupWindow : Window
{
    private bool _finished;
    private bool _closing;

    public SetupWindow()
    {
        InitializeComponent();
        Closing += (_, _) =>
        {
            _closing = true;
            // Closing the window means giving up: same as Quit.
            if (!_finished) QuitRequested?.Invoke();
        };
    }

    public event Action? RetryRequested;
    public event Action? QuitRequested;

    public void ShowProgress(DownloadProgress p)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        switch (p.Stage)
        {
            case DownloadStage.Downloading:
                StageText.Text = "Downloading the speech model";
                if (p.Total > 0)
                {
                    Progress.IsIndeterminate = false;
                    Progress.Value = (double)p.Done / p.Total;
                    AmountText.Text = $"{p.Done / 1_048_576} of {p.Total / 1_048_576} MB";
                }
                else
                {
                    Progress.IsIndeterminate = true;
                    AmountText.Text = $"{p.Done / 1_048_576} MB";
                }
                break;
            case DownloadStage.Unpacking:
                StageText.Text = "Unpacking";
                AmountText.Text = "";
                Progress.IsIndeterminate = true;
                break;
            case DownloadStage.Checking:
                StageText.Text = "Checking the files";
                AmountText.Text = "";
                Progress.IsIndeterminate = true;
                break;
        }
    }

    public void ShowLoading()
    {
        StageText.Text = "Starting the speech model";
        AmountText.Text = "";
        Progress.IsIndeterminate = true;
    }

    public void ShowError(string message)
    {
        StageText.Text = "The download did not work";
        AmountText.Text = "";
        Progress.IsIndeterminate = false;
        Progress.Value = 0;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        RetryButton.Visibility = Visibility.Visible;
    }

    public void Finish()
    {
        _finished = true;
        if (!_closing) Close();
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e) => RetryRequested?.Invoke();

    private void QuitButton_Click(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();
}
