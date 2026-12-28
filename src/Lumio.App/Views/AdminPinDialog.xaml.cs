using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lumio.App.Views;

public partial class AdminPinDialog : Window
{
    private readonly string _expectedPin;
    private string _enteredPin = string.Empty;
    private bool _closed;

    public bool IsAuthenticated { get; private set; }

    public AdminPinDialog(string expectedPin, string? title = null, string? subtitle = null, string? hint = null)
    {
        InitializeComponent();
        _expectedPin = expectedPin;
        if (title is not null) TitleText.Text = title;
        if (subtitle is not null) SubtitleText.Text = subtitle;
        if (hint is not null) HintText.Text = hint;
        UpdateDisplay();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (Owner is not { } owner)
        {
            Width = 520;
            Height = 760;
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = owner.Left;
        Top = owner.Top;
        Width = owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width;
        Height = owner.ActualHeight > 0 ? owner.ActualHeight : owner.Height;
    }

    private void UpdateDisplay()
    {
        if (string.IsNullOrEmpty(_enteredPin))
        {
            PinDisplayText.Text = "____";
        }
        else
        {
            PinDisplayText.Text = new string('•', _enteredPin.Length) + new string('_', Math.Max(0, _expectedPin.Length - _enteredPin.Length));
        }
    }

    private void OnDigitClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string digit)
        {
            if (_enteredPin.Length < 8)
            {
                _enteredPin += digit;
                UpdateDisplay();
                ErrorMessageText.Visibility = Visibility.Collapsed;

                if (_enteredPin.Length >= _expectedPin.Length)
                {
                    CheckPin();
                }
            }
        }
    }

    private void CheckPin()
    {
        if (_enteredPin == _expectedPin)
        {
            Complete(true);
        }
        else
        {
            ErrorMessageText.Text = Lumio.Core.Localization.L.T("Pin.WrongCode");
            ErrorMessageText.Visibility = Visibility.Visible;
            _enteredPin = string.Empty;
            UpdateDisplay();
        }
    }

    private void Complete(bool authenticated)
    {
        if (_closed)
            return;
        _closed = true;
        IsAuthenticated = authenticated;
        try
        {
            DialogResult = authenticated;
        }
        catch
        {
            // Window was not opened modally; closing still dismisses it.
        }
        Close();
    }

    /// <summary>Cancels the PIN prompt without authenticating (tap outside, close or Escape).</summary>
    public void Cancel() => Complete(false);

    private void OnBackspaceClick(object sender, RoutedEventArgs e)
    {
        if (_enteredPin.Length > 0)
        {
            _enteredPin = _enteredPin[..^1];
            UpdateDisplay();
            ErrorMessageText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _enteredPin = string.Empty;
        UpdateDisplay();
        ErrorMessageText.Visibility = Visibility.Collapsed;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Cancel();
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var position = e.GetPosition(DialogCard);
        var inside = position.X >= 0 && position.Y >= 0
                     && position.X <= DialogCard.ActualWidth
                     && position.Y <= DialogCard.ActualHeight;
        if (inside)
            return;

        Cancel();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Cancel();
            e.Handled = true;
        }
    }
}
