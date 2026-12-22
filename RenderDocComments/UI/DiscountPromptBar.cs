using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using RenderDocComments.Licensing;

namespace RenderDocComments.UI
{
    /// <summary>
    /// Shows a Visual Studio InfoBar (the thin banner docked directly below the<br/>
    /// main toolbar) displaying a remote-configured discount code to Free users.
    /// </summary>
    /// <remarks>
    /// <para>Scheduling rules:</para>
    /// <list type="bullet">
    /// <item><description>Skipped completely when <see cref="LicenseManager.PremiumUnlocked"/> is <c>true</c> (no network call).</description></item>
    /// <item><description>A first-run timestamp is recorded on the very first launch.</description></item>
    /// <item><description>The banner is eligible once <see cref="GracePeriodDays"/> days have elapsed since that timestamp.</description></item>
    /// <item><description>Defers until the next launch when another InfoBar was already shown in this session.</description></item>
    /// <item><description><b>Copy code</b> copies the code to clipboard, updates the status bar, and keeps the banner open.</description></item>
    /// <item><description><b>Get Premium</b> suppresses this promo code permanently, closes the banner, and opens the purchase dialog.</description></item>
    /// <item><description><b>No thanks</b> suppresses this promo code permanently and closes the banner.</description></item>
    /// <item><description>The banner's ✕ button snoozes the prompt for <see cref="SnoozeDays"/> days.</description></item>
    /// </list>
    /// <para>All state persists under the package's <see cref="AsyncPackage.UserRegistryRoot"/><br/>
    /// so it survives VS restarts and extension updates.</para>
    /// </remarks>
    internal static class DiscountPromptBar
    {
        private const string RegistrySubKeyName = "DiscountPrompt";
        private const int GracePeriodDays = 1;
        private const int SnoozeDays = 3;
        private const int StartupDelaySeconds = 20;
        private const string PromoConfigUrl = "https://dodo-live-checkout.amit-ku-p-2806.workers.dev/promo";
        private const string DefaultOfferMessage = "Save on Render Doc Comments Premium!";

        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        // ── Entry point ───────────────────────────────────────────────────────────

        /// <summary>
        /// Evaluates eligibility, fetches the active promo from the Cloudflare Worker,<br/>
        /// and displays the discount InfoBar when applicable. Designed to be called<br/>
        /// fire-and-forget from package initialization; every failure path is swallowed<br/>
        /// so the banner can never break IDE startup.
        /// </summary>
        /// <param name="package">
        /// The hosting <see cref="RenderDocCommentsPackage"/>.
        /// </param>
        public static async Task TryShowAsync(RenderDocCommentsPackage package)
        {
            try
            {
                if (LicenseManager.PremiumUnlocked) return;

                var state = ReadState(package);
                DateTime nowUtc = DateTime.UtcNow;

                if (!state.FirstRunUtc.HasValue)
                {
                    WriteState(package, "FirstRunUtcTicks", nowUtc.Ticks);
                    return;
                }
                if ((nowUtc - state.FirstRunUtc.Value).TotalDays < GracePeriodDays) return;
                if (state.SnoozeUntilUtc.HasValue && nowUtc < state.SnoozeUntilUtc.Value) return;

                // Stagger after WelcomeBar (10s) and ReviewPromptBar (15s).
                await Task.Delay(TimeSpan.FromSeconds(StartupDelaySeconds), package.DisposalToken);

                if (WelcomeBar.ShownThisSession || ReviewPromptBar.ShownThisSession) return;
                if (LicenseManager.PremiumUnlocked) return;

                PromoOffer offer = await FetchActiveOfferAsync(package.DisposalToken).ConfigureAwait(false);
                if (offer == null) return;

                nowUtc = DateTime.UtcNow;
                if (offer.StartsUtc.HasValue && nowUtc < offer.StartsUtc.Value) return;
                if (offer.ExpiresUtc.HasValue && nowUtc >= offer.ExpiresUtc.Value) return;
                if (!string.IsNullOrEmpty(state.DismissedCode)
                    && string.Equals(state.DismissedCode, offer.Code, StringComparison.OrdinalIgnoreCase))
                    return;

                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (LicenseManager.PremiumUnlocked) return;

                await ShowAsync(package, offer);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log(ex);
            }
        }

        // ── InfoBar plumbing ──────────────────────────────────────────────────────

        /// <summary>
        /// Creates the discount InfoBar UI element and attaches it to the main window's<br/>
        /// InfoBar host (the strip between the toolbar and the document tabs).
        /// </summary>
        private static async Task ShowAsync(RenderDocCommentsPackage package, PromoOffer offer)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            var factory = await package.GetServiceAsync(typeof(SVsInfoBarUIFactory)) as IVsInfoBarUIFactory;
            if (factory == null) return;

            var statusBar = await package.GetServiceAsync(typeof(SVsStatusbar)) as IVsStatusbar;

            var model = new InfoBarModel(
                new[]
                {
                    new InfoBarTextSpan($"{offer.Message} Use code "),
                    new InfoBarTextSpan(offer.Code, isBold: true),
                    new InfoBarTextSpan(" at checkout."),
                },
                new[]
                {
                    new InfoBarHyperlink("Copy code", "copy"),
                    new InfoBarHyperlink("Get Premium", "buy"),
                    new InfoBarHyperlink("No thanks", "dismiss"),
                },
                KnownMonikers.Tag,
                isCloseButtonVisible: true);

            IVsInfoBarUIElement bar = factory.CreateInfoBar(model);
            bar.Advise(new DiscountInfoBarEvents(package, offer, statusBar), out _);

            if (!(await package.GetServiceAsync(typeof(SVsShell)) is IVsShell shell)) return;
            if (ErrorHandler.Failed(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out object hostObj))) return;
            if (hostObj is IVsInfoBarHost host)
                host.AddInfoBar(bar);
        }

        /// <summary>
        /// Copies the promo code to the clipboard and reports the result in the VS status bar.
        /// </summary>
        private static void CopyCodeToClipboard(string code, IVsStatusbar statusBar)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                Clipboard.SetText(code);
                statusBar?.SetText($"Copied discount code '{code}' to clipboard.");
            }
            catch
            {
                statusBar?.SetText($"Could not copy discount code '{code}' (clipboard busy).");
            }
        }

        /// <summary>
        /// Opens the <see cref="PurchaseActivationWindow"/> centered over the Visual Studio main window.
        /// </summary>
        private static void OpenPurchaseWindow(RenderDocCommentsPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                Window owner = Application.Current?.MainWindow;
                var window = new PurchaseActivationWindow(package)
                {
                    Owner = owner,
                    WindowStartupLocation = owner != null
                        ? WindowStartupLocation.CenterOwner
                        : WindowStartupLocation.CenterScreen
                };
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                Log(ex);
            }
        }

        /// <summary>
        /// Handles clicks on the discount banner's hyperlinks and ✕ button.
        /// </summary>
        private sealed class DiscountInfoBarEvents : IVsInfoBarUIEvents
        {
            private readonly RenderDocCommentsPackage _package;
            private readonly PromoOffer _offer;
            private readonly IVsStatusbar _statusBar;
            private bool _handled;

            public DiscountInfoBarEvents(
                RenderDocCommentsPackage package,
                PromoOffer offer,
                IVsStatusbar statusBar)
            {
                _package = package;
                _offer = offer;
                _statusBar = statusBar;
            }

            public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (_handled) return;

                if (Equals(actionItem.ActionContext, "copy"))
                {
                    // Keep the InfoBar open so the user can click "Get Premium" right after.
                    CopyCodeToClipboard(_offer.Code, _statusBar);
                    return;
                }

                _handled = true;
                DismissCode(_package, _offer.Code);
                infoBarUIElement.Close();

                if (Equals(actionItem.ActionContext, "buy"))
                    OpenPurchaseWindow(_package);
            }

            public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (_handled) return;
                _handled = true;

                Snooze(_package);
            }
        }

        // ── Remote offer fetch & parsing ──────────────────────────────────────────

        /// <summary>Represents an active promo payload returned by the Worker endpoint.</summary>
        private sealed class PromoOffer
        {
            public string Code;
            public string Message;
            public DateTime? StartsUtc;
            public DateTime? ExpiresUtc;
        }

        /// <summary>
        /// Fetches and parses the current promo configuration from <see cref="PromoConfigUrl"/>.<br/>
        /// Returns <c>null</c> on HTTP failure, invalid payload, disabled flag, or empty code.
        /// </summary>
        private static async Task<PromoOffer> FetchActiveOfferAsync(CancellationToken cancellationToken)
        {
            using (var response = await _http.GetAsync(PromoConfigUrl, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return null;

                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!ReadBoolField(body, "enabled")) return null;

                string code = ReadStringField(body, "code")?.Trim();
                if (string.IsNullOrEmpty(code)) return null;

                string message = ReadStringField(body, "message")?.Trim();
                DateTime? startsUtc = ParseUtcDate(ReadStringField(body, "startsUtc"));
                DateTime? expiresUtc = ParseUtcDate(ReadStringField(body, "expiresUtc"));

                return new PromoOffer
                {
                    Code = code,
                    Message = string.IsNullOrEmpty(message) ? DefaultOfferMessage : message,
                    StartsUtc = startsUtc,
                    ExpiresUtc = expiresUtc
                };
            }
        }

        /// <summary>
        /// Parses an ISO-8601 timestamp into UTC, returning <c>null</c> when missing or invalid.
        /// </summary>
        private static DateTime? ParseUtcDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            if (DateTimeOffset.TryParse(
                    raw.Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        /// <summary>
        /// Zero-dependency, whitespace-tolerant extractor for a JSON string property.<br/>
        /// Handles both minified and pretty-printed JSON without external runtime dependencies.
        /// </summary>
        private static string ReadStringField(string json, string field)
        {
            int start = FindValueStart(json, field);
            if (start < 0 || json[start] != '"') return null;
            start++;

            var sb = new StringBuilder();
            while (start < json.Length)
            {
                char c = json[start++];
                if (c == '"') break;
                if (c == '\\' && start < json.Length)
                {
                    char esc = json[start++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u' when start + 3 < json.Length:
                            if (int.TryParse(
                                    json.Substring(start, 4),
                                    NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture,
                                    out int code))
                                sb.Append((char)code);
                            start += 4;
                            break;
                        default: sb.Append(esc); break;
                    }
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Zero-dependency, whitespace-tolerant extractor for a JSON boolean property.
        /// </summary>
        private static bool ReadBoolField(string json, string field)
        {
            int start = FindValueStart(json, field);
            if (start < 0) return false;
            return start + 3 < json.Length
                && json[start] == 't' && json[start + 1] == 'r'
                && json[start + 2] == 'u' && json[start + 3] == 'e';
        }

        /// <summary>
        /// Locates the index of the first non-whitespace character of a JSON property's value.
        /// </summary>
        private static int FindValueStart(string json, string field)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(field)) return -1;

            string needle = $"\"{field}\"";
            int idx = 0;
            while (idx < json.Length)
            {
                int found = json.IndexOf(needle, idx, StringComparison.Ordinal);
                if (found < 0) return -1;

                int pos = found + needle.Length;
                while (pos < json.Length && char.IsWhiteSpace(json[pos])) pos++;
                if (pos < json.Length && json[pos] == ':')
                {
                    pos++;
                    while (pos < json.Length && char.IsWhiteSpace(json[pos])) pos++;
                    return pos < json.Length ? pos : -1;
                }

                idx = found + needle.Length;
            }
            return -1;
        }

        // ── State persistence ─────────────────────────────────────────────────────

        /// <summary>Snapshot of the persisted discount prompt scheduling state.</summary>
        private sealed class State
        {
            /// <summary>UTC timestamp of the first-ever launch, if recorded.</summary>
            public DateTime? FirstRunUtc;

            /// <summary>UTC timestamp until which the prompt is snoozed, if any.</summary>
            public DateTime? SnoozeUntilUtc;

            /// <summary>The promo code permanently dismissed by clicking Get Premium or No thanks.</summary>
            public string DismissedCode;
        }

        /// <summary>
        /// Reads the prompt state from the package's user registry root,<br/>
        /// returning defaults when no state exists yet.
        /// </summary>
        private static State ReadState(AsyncPackage package)
        {
            var result = new State();
            try
            {
                using (var key = package.UserRegistryRoot.OpenSubKey(RegistrySubKeyName))
                {
                    if (key == null) return result;

                    long firstRun = Convert.ToInt64(key.GetValue("FirstRunUtcTicks", 0L));
                    if (firstRun > 0) result.FirstRunUtc = new DateTime(firstRun, DateTimeKind.Utc);

                    long snooze = Convert.ToInt64(key.GetValue("SnoozeUntilUtcTicks", 0L));
                    if (snooze > 0) result.SnoozeUntilUtc = new DateTime(snooze, DateTimeKind.Utc);

                    result.DismissedCode = key.GetValue("DismissedCode", null) as string;
                }
            }
            catch { /* fall back to defaults */ }
            return result;
        }

        /// <summary>
        /// Writes a single value into the prompt's registry sub-key.
        /// </summary>
        private static void WriteState(AsyncPackage package, string valueName, object value)
        {
            try
            {
                using (var key = package.UserRegistryRoot.CreateSubKey(RegistrySubKeyName))
                {
                    key.SetValue(valueName, value);
                }
            }
            catch { /* persistence failure is non-fatal */ }
        }

        /// <summary>
        /// Snoozes the prompt for another <see cref="SnoozeDays"/> days.
        /// </summary>
        private static void Snooze(AsyncPackage package) =>
            WriteState(package, "SnoozeUntilUtcTicks", DateTime.UtcNow.AddDays(SnoozeDays).Ticks);

        /// <summary>
        /// Permanently suppresses the given promo code (user clicked Get Premium or No thanks).
        /// </summary>
        private static void DismissCode(AsyncPackage package, string code) =>
            WriteState(package, "DismissedCode", code ?? string.Empty);

        /// <summary>
        /// Logs an exception to the VS activity log; never throws.
        /// </summary>
        private static void Log(Exception ex)
        {
            try { ActivityLog.LogError("RenderDocComments", ex.ToString()); } catch { }
        }
    }
}
