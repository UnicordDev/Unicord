﻿using System;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.ApplicationModel;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// hCaptcha in the built-in WebView (EdgeHTML), for where <see cref="CaptchaRequestDialog"/>'s WebView2 is
    /// missing: 32-bit ARM, which is every Windows 10 Mobile phone.
    ///
    /// The widget runs on a real discord.com page (robots.txt, a plain text file with no scripts or CSP of its
    /// own): hCaptcha binds each answer to the page's host, and Discord refuses an answer from elsewhere. A QR
    /// login's ticket is then spent (20042, "Invalid remote authentication ticket"): that is what a page in the
    /// app's package (ms-appx-web) gave, even with hCaptcha told host=discord.com. The script is put in with
    /// InvokeScriptAsync, and the answer comes back through window.external.notify, which the manifest's
    /// ApplicationContentUriRules allow discord.com to call.
    /// </summary>
    public sealed partial class EdgeCaptchaDialog : ContentDialog
    {
        private const string HostPage = "https://discord.com/robots.txt";

        private readonly string _siteKey;
        private readonly string _rqdata;
        private bool _injected;

        public DiscordCaptchaResponse CaptchaResponse { get; private set; } = new DiscordCaptchaResponse();

        public EdgeCaptchaDialog(DiscordCaptchaRequest request)
            : this(request.SiteKey, request.RequestData) { }

        public EdgeCaptchaDialog(string siteKey, string rqdata)
        {
            InitializeComponent();
            _siteKey = siteKey;
            _rqdata = rqdata;
        }

        /// <summary>Whether this process has no WebView2, so captchas need this dialog: 32-bit ARM builds.</summary>
        public static bool IsNeeded => Package.Current.Id.Architecture == ProcessorArchitecture.Arm;

        /// <summary>The dialog this platform's captchas use; the solution, or null when cancelled.</summary>
        public static async Task<string> SolveAsync(DiscordCaptchaRequest request)
        {
            if (IsNeeded)
            {
                var edge = new EdgeCaptchaDialog(request);
                await edge.ShowAsync();
                return edge.CaptchaResponse.Solution;
            }

            var dialog = new CaptchaRequestDialog(request);
            await dialog.ShowAsync();
            return dialog.CaptchaResponse.Solution;
        }

        private void ContentDialog_Loaded(object sender, RoutedEventArgs e)
        {
            CaptchaWebView.NavigationCompleted += CaptchaWebView_NavigationCompleted;
            CaptchaWebView.Navigate(new Uri(HostPage));
        }

        private async void CaptchaWebView_NavigationCompleted(WebView sender, WebViewNavigationCompletedEventArgs args)
        {
            if (_injected)
                return;

            if (!args.IsSuccess)
            {
                Title = "Couldn't reach Discord for the captcha (" + args.WebErrorStatus + ").";
                Services.RemoteAuthClient.Log("captcha page: navigation failed, " + args.WebErrorStatus);
                return;
            }

            _injected = true;
            try
            {
                await CaptchaWebView.InvokeScriptAsync("eval", new[] { Script() });
            }
            catch (Exception ex)
            {
                Title = "The captcha didn't start: " + ex.Message;
                Services.RemoteAuthClient.Log("captcha page: script failed, " + ex.Message);
            }
        }

        /// <summary>
        /// Replaces the page with hCaptcha's checkbox, as yapfast and waffle show it (render, then setData with the
        /// rqdata, and the user clicks it). ES5 only: EdgeHTML 16 is Windows 10 Mobile's last.
        /// </summary>
        private string Script()
        {
            var dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
            return @"(function () {
  var SITEKEY = " + JsonConvert.ToString(_siteKey ?? "") + @";
  var RQDATA = " + JsonConvert.ToString(_rqdata ?? "") + @";
  var THEME = " + JsonConvert.ToString(dark ? "dark" : "light") + @";
  function send(msg) { window.external.notify(JSON.stringify(msg)); }
  document.documentElement.innerHTML =
    '<head><meta name=""viewport"" content=""width=device-width, initial-scale=1""></head>' +
    '<body style=""margin:0;display:flex;align-items:center;justify-content:center;min-height:100vh;background:' +
    (THEME === 'dark' ? '#2b2b2b' : '#f3f3f3') + '""><div id=""box""></div></body>';
  window.unicordReady = function () {
    try {
      var id = hcaptcha.render('box', {
        sitekey: SITEKEY,
        theme: THEME,
        callback: function (key) { send({ op: 'captcha_complete', token: key }); },
        'error-callback': function (err) { send({ op: 'captcha_error', error: String(err) }); }
      });
      if (RQDATA) hcaptcha.setData(id, { rqdata: RQDATA });
    } catch (e) {
      send({ op: 'captcha_error', error: String(e) });
    }
  };
  var s = document.createElement('script');
  s.src = 'https://js.hcaptcha.com/1/api.js?onload=unicordReady&render=explicit&recaptchacompat=off';
  s.async = true;
  s.onerror = function () { send({ op: 'captcha_error', error: 'hCaptcha did not load' }); };
  document.body.appendChild(s);
})();";
        }

        private void CaptchaWebView_ScriptNotify(object sender, NotifyEventArgs e)
        {
            var msg = JObject.Parse(e.Value);
            switch ((string)msg["op"])
            {
                case "captcha_complete":
                    CaptchaResponse = new DiscordCaptchaResponse((string)msg["token"]);
                    IsPrimaryButtonEnabled = true;
                    Hide();
                    break;
                case "captcha_error":
                    Title = "The captcha failed: " + (string)msg["error"];
                    Services.RemoteAuthClient.Log("captcha page: " + (string)msg["error"]);
                    break;
            }
        }
    }
}
