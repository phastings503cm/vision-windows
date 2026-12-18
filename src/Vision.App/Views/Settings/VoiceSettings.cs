using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Vision.App.Infrastructure;
using Vision.App.Infrastructure.Speech;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - Settings › General › Voice
//
// Voice input's language, where speech is recognized, the two ways it can send by itself, and reading replies aloud: who reads
// (a Windows voice or ElevenLabs), how fast, and the ElevenLabs voice and model. Vision for macOS's VoiceSettingsSection and
// ElevenLabsVoiceSettings, with Windows' words (this PC, Microsoft's online speech service, Windows Settings) and the two
// Windows privacy switches voice input depends on. The languages, the on-device check, the privacy switches and the ElevenLabs
// voice list are read off the UI thread.

internal static class VoiceSettings
{
    public static void AddTo(Panel page, AppModel model)
    {
        var config = model.Config;
        page.Children.Add(Ui.Section("Voice"));

        // The language, and whether this PC recognizes it by itself.
        var onDeviceNote = Ui.Secondary("Otherwise Microsoft's online speech service recognizes it.");
        var language = new ComboBox { MinWidth = 220 };
        language.Items.Add(new ComboBoxItem { Content = "System", Tag = "", IsSelected = config.DictationLanguage.Length == 0 });
        if (config.DictationLanguage.Length > 0)
            language.Items.Add(new ComboBoxItem { Content = OnlineDictationEngine.LanguageName(config.DictationLanguage), Tag = config.DictationLanguage, IsSelected = true });
        var filling = false;
        language.SelectionChanged += (_, _) =>
        {
            if (filling || language.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            config.DictationLanguage = tag;
            ShowOnDevice();
        };
        page.Children.Add(Ui.Row("Language", "What voice input listens for.", language, Icons.Microphone));

        var onDevice = Ui.Toggle(config.DictationPreferOnDevice, on => config.DictationPreferOnDevice = on);
        page.Children.Add(Ui.Row("Recognize speech on this PC when possible", null, onDevice, below: onDeviceNote));

        // Windows' switches voice input depends on.
        var microphone = Ui.Secondary("");
        page.Children.Add(Ui.Row("Microphone", null, Ui.Button("Open Windows Settings", () => ShellIntegration.Open(SpeechPrivacy.MicrophoneSettings)),
            below: microphone));
        var online = Ui.Secondary("");
        page.Children.Add(Ui.Row("Online speech recognition", null, Ui.Button("Open Windows Settings", () => ShellIntegration.Open(SpeechPrivacy.SpeechSettings)),
            below: online));

        // Sending by itself.
        var pause = new Slider
        {
            Minimum = 1, Maximum = 5, TickFrequency = 0.5, IsSnapToTickEnabled = true, SmallChange = 0.5, LargeChange = 0.5, Width = 200,
            Value = Math.Clamp(config.DictationSilence, 1, 5), TickPlacement = TickPlacement.None, VerticalAlignment = VerticalAlignment.Center,
        };
        var pauseLabel = Ui.Text("", 12.5, wrap: false);
        pauseLabel.VerticalAlignment = VerticalAlignment.Center;
        pauseLabel.Margin = new Thickness(0, 0, 12, 0);
        pauseLabel.MinWidth = 80;
        void ShowPause() => pauseLabel.Text = $"Pause: {pause.Value.ToString("F1", CultureInfo.CurrentCulture)} s";
        ShowPause();
        pause.ValueChanged += (_, _) =>
        {
            config.DictationSilenceSeconds = pause.Value;
            ShowPause();
        };
        var pauseRow = Ui.Stack(Orientation.Horizontal, pauseLabel, pause);
        pauseRow.Visibility = config.DictationSendOnSilence ? Visibility.Visible : Visibility.Collapsed;
        page.Children.Add(Ui.Row("Send when I stop talking", "After a pause, voice input stops and sends the prompt.",
            Ui.Toggle(config.DictationSendOnSilence, on =>
            {
                config.DictationSendOnSilence = on;
                pauseRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }), Icons.Send, below: pauseRow));
        page.Children.Add(Ui.Row("Say “send it” to send",
            "Ending with “send it” (or “send” after a full stop) sends the prompt without the command.",
            Ui.Toggle(config.DictationVoiceSend, on => config.DictationVoiceSend = on)));

        // Reading replies aloud.
        page.Children.Add(Ui.Row("Read replies aloud",
            "Each reply in the chat on screen is spoken when its turn ends, without code blocks. Ctrl+. stops it.",
            Ui.Toggle(config.ReadRepliesAloud, on => config.ReadRepliesAloud = on), Icons.Volume));
        var speed = new Slider
        {
            Minimum = ReadAloudPace.Slowest, Maximum = ReadAloudPace.Fastest, TickFrequency = 0.05, IsSnapToTickEnabled = true, SmallChange = 0.05,
            LargeChange = 0.1, Width = 200, Value = Math.Clamp(config.ReadAloudPace, ReadAloudPace.Slowest, ReadAloudPace.Fastest),
            VerticalAlignment = VerticalAlignment.Center,
        };
        speed.ValueChanged += (_, _) => config.ReadAloudRate = Math.Round(speed.Value, 2);
        var slower = Ui.Secondary("Slower");
        slower.Margin = new Thickness(0, 0, 8, 0);
        slower.VerticalAlignment = VerticalAlignment.Center;
        var faster = Ui.Secondary("Faster");
        faster.Margin = new Thickness(8, 0, 0, 0);
        faster.VerticalAlignment = VerticalAlignment.Center;
        page.Children.Add(Ui.Row("Reading speed", null, Ui.Stack(Orientation.Horizontal, slower, speed, faster)));

        // Who reads: a Windows voice or ElevenLabs.
        var engine = new ComboBox { MinWidth = 160 };
        foreach (var option in new[] { ReadAloudEngine.System, ReadAloudEngine.ElevenLabs })
            engine.Items.Add(new ComboBoxItem { Content = option.Label(), Tag = option.Raw(), IsSelected = ReadAloudEngines.FromRaw(config.ReadAloudEngine) == option });
        var elevenLabs = new ElevenLabsVoicePanel(model);
        engine.SelectionChanged += (_, _) =>
        {
            if (engine.SelectedItem is not ComboBoxItem { Tag: string raw }) return;
            config.ReadAloudEngine = raw;
            elevenLabs.Refresh();
        };
        page.Children.Add(Ui.Row("Voice", "Who reads replies aloud.", engine, Icons.Volume));
        page.Children.Add(elevenLabs);

        var footer = Ui.Secondary("Ctrl+Shift+Space (Session › Start Voice Input) or the microphone beside the prompt types what you say at the caret; " +
                                  "Ctrl+Shift+Space again or Esc stops. The speaker beside a reply reads it aloud.");
        footer.Margin = new Thickness(2, 6, 0, 0);
        page.Children.Add(footer);

        // Off the UI thread: the languages, whether this PC recognizes the chosen one, and Windows' switches.
        async void ShowOnDevice()
        {
            var chosen = config.DictationLanguage;
            onDeviceNote.Text = "Otherwise Microsoft's online speech service recognizes it.";
            bool? supported;
            try
            {
                supported = await Task.Run(() => DictationEngines.SupportsOnDevice(chosen));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                supported = null;
            }
            if (chosen != config.DictationLanguage) return;
            onDeviceNote.Text = supported switch
            {
                true => "This language works on this PC: what you say doesn't leave it.",
                false => "This language is recognized by Microsoft's online speech service, so voice input needs a network connection and " +
                         "Online speech recognition turned on in Windows.",
                null => "Otherwise Microsoft's online speech service recognizes it.",
            };
        }

        async void LoadLanguages()
        {
            try
            {
                var (systemName, languages) = await Task.Run(() => (DictationEngines.SystemLanguageName(), DictationEngines.Languages()));
                filling = true;
                try
                {
                    language.Items.Clear();
                    language.Items.Add(new ComboBoxItem { Content = $"System ({systemName})", Tag = "", IsSelected = config.DictationLanguage.Length == 0 });
                    var found = config.DictationLanguage.Length == 0;
                    foreach (var (tag, name) in languages)
                    {
                        var selected = string.Equals(tag, config.DictationLanguage, StringComparison.OrdinalIgnoreCase);
                        found |= selected;
                        language.Items.Add(new ComboBoxItem { Content = name, Tag = tag, IsSelected = selected });
                    }
                    // A language chosen before that this PC no longer lists is still shown.
                    if (!found)
                        language.Items.Add(new ComboBoxItem { Content = OnlineDictationEngine.LanguageName(config.DictationLanguage), Tag = config.DictationLanguage, IsSelected = true });
                }
                finally
                {
                    filling = false;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The list stays at "System" (and the chosen language).
            }
        }

        async void ShowPrivacy()
        {
            PrivacyState mic, speech;
            try
            {
                (mic, speech) = await Task.Run(() => (SpeechPrivacy.Microphone(), SpeechPrivacy.OnlineSpeech()));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                (mic, speech) = (PrivacyState.Unknown, PrivacyState.Unknown);
            }
            microphone.Text = mic == PrivacyState.Denied ? "Off for desktop apps — voice input can't hear you" : "Allowed for desktop apps";
            microphone.SetResourceReference(TextBlock.ForegroundProperty, mic == PrivacyState.Denied ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
            online.Text = speech switch
            {
                PrivacyState.Allowed => "On",
                PrivacyState.Denied => "Off — only languages this PC recognizes by itself work",
                _ => "Windows didn't say",
            };
        }

        LoadLanguages();
        ShowOnDevice();
        ShowPrivacy();
        // Back from Windows Settings: the switches as they are now.
        Window? watched = null;
        void OnActivated(object? sender, EventArgs e) => ShowPrivacy();
        page.Loaded += (_, _) =>
        {
            if (watched is not null || Window.GetWindow(page) is not { } window) return;
            watched = window;
            window.Activated += OnActivated;
        };
        page.Unloaded += (_, _) =>
        {
            if (watched is not null) watched.Activated -= OnActivated;
            watched = null;
        };
    }

    /// <summary>The ElevenLabs voice and model Read Aloud uses, under the "Voice" choice while ElevenLabs is chosen: a way to
    /// Integrations when no key is saved; otherwise the account's voices (listed off the UI thread and remembered, so the picker
    /// has them at once next time), the model, and Refresh Voices.</summary>
    private sealed class ElevenLabsVoicePanel : StackPanel
    {
        private readonly AppModel _model;
        private AppConfig Config => _model.Config;
        private bool _listing;
        private string? _failure;
        private int _listed;

        public ElevenLabsVoicePanel(AppModel model)
        {
            _model = model;
            Loaded += (_, _) =>
            {
                Config.IntegrationsChanged -= OnIntegrationsChanged;
                Config.IntegrationsChanged += OnIntegrationsChanged;
                Refresh();
            };
            Unloaded += (_, _) => Config.IntegrationsChanged -= OnIntegrationsChanged;
            Refresh();
        }

        private bool Configured => Config.ConfiguredIntegrations.Contains(Integration.ElevenLabs);

        private void OnIntegrationsChanged(Integration integration)
        {
            if (integration != Integration.ElevenLabs) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => OnIntegrationsChanged(integration));
                return;
            }
            // Another key may be another account's: its voices are listed afresh.
            _listed = 0;
            _failure = null;
            Refresh();
        }

        public void Refresh()
        {
            Children.Clear();
            if (ReadAloudEngines.FromRaw(Config.ReadAloudEngine) != ReadAloudEngine.ElevenLabs) return;
            if (!Configured)
            {
                Children.Add(Ui.Row("ElevenLabs", "Add an ElevenLabs key in Integrations to use its voices. Until then the Windows voice reads.",
                    Ui.Button("Integrations…", () => _model.ShowSettings(SettingsTab.Integrations))));
                return;
            }

            // The voice: ElevenLabs' default, the account's voices, and a saved one no longer listed.
            var voice = new ComboBox { MinWidth = 240 };
            voice.Items.Add(new ComboBoxItem { Content = $"Default ({ElevenLabsClient.FallbackVoice.Name})", Tag = "", IsSelected = Config.ElevenLabsVoiceId.Length == 0 });
            foreach (var listed in Config.ElevenLabsVoices)
                voice.Items.Add(new ComboBoxItem
                {
                    Content = string.IsNullOrEmpty(listed.Category) ? listed.Name : $"{listed.Name} · {listed.Category}",
                    Tag = listed.Id,
                    IsSelected = listed.Id == Config.ElevenLabsVoiceId,
                });
            if (Config.ElevenLabsVoiceId.Length > 0 && Config.ElevenLabsVoices.All(v => v.Id != Config.ElevenLabsVoiceId))
                voice.Items.Add(new ComboBoxItem
                {
                    Content = Config.ElevenLabsVoiceName.Length > 0 ? Config.ElevenLabsVoiceName : Config.ElevenLabsVoiceId,
                    Tag = Config.ElevenLabsVoiceId,
                    IsSelected = true,
                });
            voice.SelectionChanged += (_, _) =>
            {
                if (voice.SelectedItem is not ComboBoxItem { Tag: string id }) return;
                // The name goes with the id (a saved voice no longer listed keeps the name it had).
                var name = Config.ElevenLabsVoices.FirstOrDefault(v => v.Id == id)?.Name
                           ?? (id.Length > 0 && id == Config.ElevenLabsVoiceId ? Config.ElevenLabsVoiceName : "");
                Config.ElevenLabsVoiceId = id;
                Config.ElevenLabsVoiceName = name;
            };
            Children.Add(Ui.Row("ElevenLabs voice", null, voice));

            // The model.
            var modelPicker = new ComboBox { MinWidth = 240 };
            foreach (var option in ElevenLabsClient.Models)
                modelPicker.Items.Add(new ComboBoxItem { Content = option.Name, Tag = option.Id, IsSelected = option.Id == Config.ElevenLabsModel });
            if (modelPicker.SelectedItem is null && modelPicker.Items.Count > 0) ((ComboBoxItem)modelPicker.Items[0]).IsSelected = true;
            modelPicker.SelectionChanged += (_, _) =>
            {
                if (modelPicker.SelectedItem is ComboBoxItem { Tag: string id }) Config.ElevenLabsModel = id;
            };
            Children.Add(Ui.Row("ElevenLabs model", null, modelPicker));

            // What it costs, or why the voices couldn't be listed, and Refresh Voices.
            var caption = Ui.Secondary(_failure ?? "Each reply read uses one ElevenLabs character per character of text. If a request fails, the Windows voice reads instead.");
            if (_failure is not null) caption.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            var refresh = Ui.Button(_listing ? "Listing…" : "Refresh Voices", () => _ = ListVoicesAsync());
            refresh.IsEnabled = !_listing;
            var row = new DockPanel { LastChildFill = true };
            refresh.Margin = new Thickness(16, 0, 0, 0);
            refresh.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(refresh, Dock.Right);
            row.Children.Add(refresh);
            row.Children.Add(caption);
            Children.Add(Ui.Card(row));

            // The voices load by themselves the first time, and again after the key changed.
            if (Config.ElevenLabsVoices.Count == 0 && !_listing && _failure is null && _listed == 0) _ = ListVoicesAsync();
        }

        /// <summary>The account's voices, listed off the UI thread and remembered; the chosen voice's name is brought up to date.</summary>
        private async Task ListVoicesAsync()
        {
            if (_listing) return;
            _listing = true;
            _failure = null;
            _listed++;
            Refresh();
            var keys = Config.IntegrationKeys;
            try
            {
                var voices = await Task.Run(async () => keys.Key(Integration.ElevenLabs) is { } key
                    ? await new ElevenLabsClient(key).VoicesAsync()
                    : throw new IntegrationException("No ElevenLabs key is saved."));
                Config.SetElevenLabsVoices(voices);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _failure = $"Couldn't list voices: {error.Message}";
            }
            finally
            {
                _listing = false;
            }
            Refresh();
        }
    }
}
