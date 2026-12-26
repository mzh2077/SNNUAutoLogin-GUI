using CommunityToolkit.Mvvm.ComponentModel;

namespace SNNUAutoLogin;

/// <summary>图片验证码面板状态的纯逻辑 ViewModel。</summary>
public sealed partial class CaptchaViewModel : ObservableObject
{
    private string _hint = "需要输入验证码";
    private string _input = "";
    private bool _isVisible;
    private bool _isSubmitting;

    public string Hint
    {
        get => _hint;
        set => SetProperty(ref _hint, value);
    }

    public string Input
    {
        get => _input;
        set
        {
            if (SetProperty(ref _input, value))
                OnPropertyChanged(nameof(CanSubmit));
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public bool IsSubmitting
    {
        get => _isSubmitting;
        set
        {
            if (SetProperty(ref _isSubmitting, value))
                OnPropertyChanged(nameof(CanSubmit));
        }
    }

    public bool CanSubmit => !IsSubmitting && !string.IsNullOrWhiteSpace(Input);

    public void ShowChallenge(string? hint)
    {
        Hint = string.IsNullOrWhiteSpace(hint) ? "需要输入验证码" : hint.Trim();
        Input = "";
        IsVisible = true;
        IsSubmitting = false;
    }

    public void Reset()
    {
        Input = "";
        IsVisible = false;
        IsSubmitting = false;
    }
}
