using System.Globalization;
using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ePriTrackerBackend.Services.Notification
{
    public interface IEmailService
    {
        Task SendPriceDropEmailAsync(string recipientEmail, string recipientName, string productName, decimal newPrice, decimal targetPrice, string productLink);

        /// <summary>A tracked product was removed from the platform – the system stopped crawling its price.</summary>
        Task SendProductDelistedEmailAsync(string recipientEmail, string recipientName, string productName, decimal? lastPrice, string productLink);
    }

    public interface IVerificationEmailSender
    {
        Task SendVerificationCodeAsync(string recipientEmail, string code);
    }

    public interface IPasswordSetupEmailSender
    {
        Task SendPasswordSetupCodeAsync(string recipientEmail, string code);
    }

    public interface IPasswordChangeEmailSender
    {
        Task SendPasswordChangeCodeAsync(string recipientEmail, string code);
    }

    public sealed class VerificationEmailException : Exception
    {
        public VerificationEmailException(string message, Exception inner = null, bool deliveryUncertain = false) : base(message, inner)
            => DeliveryUncertain = deliveryUncertain;

        public bool DeliveryUncertain { get; }
    }

    public class EmailService : IEmailService, IVerificationEmailSender, IPasswordSetupEmailSender, IPasswordChangeEmailSender
    {
        private readonly IConfiguration _config;
        private readonly ILogger<EmailService> _logger;

        public EmailService(IConfiguration config, ILogger<EmailService> logger)
        {
            _config = config;
            _logger = logger;
        }

        // Jobs run independently of the user's language preference, so every message includes Vietnamese first and English below.
        public Task SendPriceDropEmailAsync(string recipientEmail, string recipientName, string productName, decimal newPrice, decimal targetPrice, string productLink)
        {
            var (subject, html) = BuildPriceDropEmail(recipientName, productName, newPrice, targetPrice, productLink);
            return SendAsync(recipientEmail, recipientName, subject, html, "price alert");
        }

        public Task SendProductDelistedEmailAsync(string recipientEmail, string recipientName, string productName, decimal? lastPrice, string productLink)
        {
            var (subject, html) = BuildDelistedEmail(recipientName, productName, lastPrice, productLink);
            return SendAsync(recipientEmail, recipientName, subject, html, "delisted product");
        }

        public Task SendVerificationCodeAsync(string recipientEmail, string code)
        {
            var (subject, html) = BuildVerificationEmail(code);
            return SendAsync(recipientEmail, "", subject, html, "email verification", required: true);
        }

        public Task SendPasswordSetupCodeAsync(string recipientEmail, string code)
        {
            var (subject, html) = BuildPasswordSetupEmail(code);
            return SendAsync(recipientEmail, "", subject, html, "password setup", required: true);
        }

        public Task SendPasswordChangeCodeAsync(string recipientEmail, string code)
        {
            var (subject, html) = BuildPasswordChangeEmail(code);
            return SendAsync(recipientEmail, "", subject, html, "password change", required: true, hideRecipient: true);
        }

        public static (string Subject, string Html) BuildVerificationEmail(string code)
            => BuildCodeEmail(
                "[ePriTracker] Xác thực địa chỉ email | Verify your email address",
                "Xác thực địa chỉ email",
                "Sử dụng mã bên dưới để xác thực địa chỉ email cho tài khoản ePriTracker của bạn.",
                "Mã có hiệu lực trong 10 phút. Nếu bạn không thực hiện yêu cầu này, vui lòng bỏ qua email.",
                "Verify your email address",
                "Use the code below to verify the email address for your ePriTracker account.",
                "This code is valid for 10 minutes. If you did not make this request, you can ignore this email.",
                code);

        public static (string Subject, string Html) BuildPasswordSetupEmail(string code)
            => BuildCodeEmail(
                "[ePriTracker] Thiết lập mật khẩu | Set up your password",
                "Thiết lập mật khẩu",
                "Nhập mã bên dưới trong ePriTracker để thiết lập mật khẩu cho tài khoản của bạn.",
                "Mã có hiệu lực trong 10 phút. Nếu bạn không thực hiện yêu cầu này, vui lòng bỏ qua email.",
                "Set up your password",
                "Enter the code below in ePriTracker to set a password for your account.",
                "This code is valid for 10 minutes. If you did not make this request, you can ignore this email.",
                code);

        public static (string Subject, string Html) BuildPasswordChangeEmail(string code)
            => BuildCodeEmail(
                "[ePriTracker] Yêu cầu đổi mật khẩu | Password change request",
                "Xác nhận yêu cầu đổi mật khẩu",
                "Nhập mã bên dưới để hoàn tất việc đổi mật khẩu.",
                "Mã có hiệu lực trong 10 phút. Nếu bạn không yêu cầu đổi mật khẩu, vui lòng bỏ qua email; mật khẩu hiện tại chưa bị thay đổi.",
                "Confirm your password change",
                "Enter the code below to complete your password change.",
                "This code is valid for 10 minutes. If you did not request a password change, ignore this email; your current password has not been changed.",
                code);

        private static (string Subject, string Html) BuildCodeEmail(
            string subject,
            string titleVi,
            string introductionVi,
            string noteVi,
            string titleEn,
            string introductionEn,
            string noteEn,
            string code)
        {
            string safeCode = WebUtility.HtmlEncode(code ?? "");
            string vietnamese = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>{titleVi}</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>{introductionVi}</p>
                <div style='margin:20px 0;padding:18px 16px;text-align:center;background:#f8fafc;border:1px solid #dfe4ea;border-radius:6px;'>
                    <div style='margin-bottom:8px;color:#667085;font-size:12px;letter-spacing:1px;'>MÃ XÁC THỰC</div>
                    <div style='color:#172b4d;font-family:Arial,sans-serif;font-size:30px;font-weight:700;letter-spacing:7px;'>{safeCode}</div>
                </div>
                <p style='margin:0;color:#667085;font-size:14px;line-height:1.6;'>{noteVi}</p>";
            string english = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>{titleEn}</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>{introductionEn}</p>
                <div style='margin:20px 0;padding:18px 16px;text-align:center;background:#f8fafc;border:1px solid #dfe4ea;border-radius:6px;'>
                    <div style='margin-bottom:8px;color:#667085;font-size:12px;letter-spacing:1px;'>VERIFICATION CODE</div>
                    <div style='color:#172b4d;font-family:Arial,sans-serif;font-size:30px;font-weight:700;letter-spacing:7px;'>{safeCode}</div>
                </div>
                <p style='margin:0;color:#667085;font-size:14px;line-height:1.6;'>{noteEn}</p>";

            return (subject, Layout(vietnamese, english));
        }

        /// <summary>Subject + body of the target price email (bilingual). Separate so tests do not need SMTP.</summary>
        public static (string Subject, string Html) BuildPriceDropEmail(string recipientName, string productName, decimal newPrice, decimal targetPrice, string productLink)
        {
            string name = WebUtility.HtmlEncode(productName ?? "");
            string safeLink = SafeHttpLink(productLink);
            string subjectName = SubjectProductName(productName);
            string vietnamese = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>Sản phẩm đã đạt giá mục tiêu</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>Kính chào {Greeting(recipientName, "Quý khách")},</p>
                <p style='margin:0 0 20px;color:#344054;font-size:15px;line-height:1.6;'>Sản phẩm bạn đang theo dõi vừa đạt mức giá mục tiêu đã thiết lập.</p>
                {ProductDetails(name, "Sản phẩm", "Giá hiện tại", FormatPriceVi(newPrice), "Giá mục tiêu", FormatPriceVi(targetPrice))}
                {ProductLinkButton(safeLink, "Xem sản phẩm")}";
            string english = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>Your price target has been reached</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>Dear {Greeting(recipientName, "Customer")},</p>
                <p style='margin:0 0 20px;color:#344054;font-size:15px;line-height:1.6;'>A product you are tracking has reached the price target you set.</p>
                {ProductDetails(name, "Product", "Current price", NotificationService.FormatPrice(newPrice), "Your target", NotificationService.FormatPrice(targetPrice))}
                {ProductLinkButton(safeLink, "View product")}";

            return ($"[ePriTracker] Giá mục tiêu đã đạt: {subjectName} | Price target reached", Layout(vietnamese, english));
        }

        /// <summary>Subject + body of the product removed email (bilingual).</summary>
        public static (string Subject, string Html) BuildDelistedEmail(string recipientName, string productName, decimal? lastPrice, string productLink)
        {
            string name = WebUtility.HtmlEncode(productName ?? "");
            string priceVi = lastPrice > 0 ? FormatPriceVi(lastPrice.Value) : "Chưa ghi nhận";
            string priceEn = lastPrice > 0 ? NotificationService.FormatPrice(lastPrice.Value) : "Not recorded";
            string safeLink = SafeHttpLink(productLink);
            string subjectName = SubjectProductName(productName);
            string vietnamese = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>Sản phẩm không còn khả dụng</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>Kính chào {Greeting(recipientName, "Quý khách")},</p>
                <p style='margin:0 0 20px;color:#344054;font-size:15px;line-height:1.6;'>Sau nhiều lần kiểm tra trong 24 giờ, trang sản phẩm không còn truy cập được. ePriTracker đã dừng cập nhật giá cho sản phẩm này.</p>
                {ProductDetails(name, "Sản phẩm", "Giá gần nhất ghi nhận", priceVi)}
                <p style='margin:16px 0 0;color:#344054;font-size:15px;line-height:1.6;'>Sản phẩm vẫn được giữ trong danh sách theo dõi của bạn. Bạn có thể gỡ sản phẩm hoặc tìm sản phẩm thay thế trong ePriTracker.</p>
                {ProductLinkButton(safeLink, "Mở liên kết đã theo dõi")}";
            string english = $@"
                <h1 style='margin:0 0 16px;color:#172b4d;font-size:24px;line-height:1.3;font-weight:600;'>Product no longer available</h1>
                <p style='margin:0 0 16px;color:#344054;font-size:15px;line-height:1.6;'>Dear {Greeting(recipientName, "Customer")},</p>
                <p style='margin:0 0 20px;color:#344054;font-size:15px;line-height:1.6;'>After repeated checks over 24 hours, the product page could no longer be reached. ePriTracker has stopped updating its price.</p>
                {ProductDetails(name, "Product", "Last recorded price", priceEn)}
                <p style='margin:16px 0 0;color:#344054;font-size:15px;line-height:1.6;'>The product remains in your tracking list. You can remove it or look for an alternative in ePriTracker.</p>
                {ProductLinkButton(safeLink, "Open tracked product link")}";

            return ($"[ePriTracker] Sản phẩm không còn khả dụng: {subjectName} | Product unavailable", Layout(vietnamese, english));
        }

        private static string Greeting(string recipientName, string fallback)
            => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(recipientName) ? fallback : recipientName);

        private static string SubjectProductName(string productName)
        {
            var safeName = string.Concat((productName ?? "").Where(c => !char.IsControl(c))).Trim();
            return safeName.Length > 80 ? safeName.Substring(0, 80) : safeName;
        }

        private static string SafeHttpLink(string productLink)
        {
            if (!Uri.TryCreate(productLink, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return "";
            return WebUtility.HtmlEncode(uri.AbsoluteUri);
        }

        private static string ProductDetails(string productName, string productLabel, string priceLabel, string priceValue)
            => ProductDetails(productName, productLabel, priceLabel, priceValue, null, null);

        private static string ProductDetails(
            string productName,
            string productLabel,
            string priceLabel,
            string priceValue,
            string targetLabel,
            string targetValue)
        {
            string targetRow = string.IsNullOrEmpty(targetLabel)
                ? ""
                : $@"<tr>
                        <td style='padding:12px 16px;border-top:1px solid #e4e7ec;color:#667085;font-size:14px;'>{targetLabel}</td>
                        <td align='right' style='padding:12px 16px;border-top:1px solid #e4e7ec;color:#172b4d;font-size:14px;font-weight:600;'>{targetValue}</td>
                    </tr>";
            return $@"
                <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='margin:0 0 20px;border:1px solid #e4e7ec;border-radius:6px;border-collapse:separate;background:#ffffff;'>
                    <tr>
                        <td style='padding:12px 16px;border-bottom:1px solid #e4e7ec;color:#667085;font-size:14px;'>{productLabel}</td>
                        <td align='right' style='padding:12px 16px;border-bottom:1px solid #e4e7ec;color:#172b4d;font-size:14px;font-weight:600;'>{productName}</td>
                    </tr>
                    <tr>
                        <td style='padding:12px 16px;color:#667085;font-size:14px;'>{priceLabel}</td>
                        <td align='right' style='padding:12px 16px;color:#c2410c;font-size:16px;font-weight:700;'>{priceValue}</td>
                    </tr>
                    {targetRow}
                </table>";
        }

        private static string ProductLinkButton(string safeLink, string label)
            => string.IsNullOrEmpty(safeLink)
                ? ""
                : $@"<p style='margin:20px 0 0;'>
                        <a href=""{safeLink}"" style='display:inline-block;padding:12px 18px;border-radius:5px;background:#b54708;color:#ffffff;font-size:14px;font-weight:600;text-decoration:none;'>{label}</a>
                    </p>";

        /// <summary>"1.500.000 ₫" – localized price format for Vietnamese email copy.</summary>
        public static string FormatPriceVi(decimal price)
            => $"{price.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"))} ₫";

        private static string Layout(string vietnamese, string english) => $@"<!doctype html>
            <html lang='vi'>
            <head>
                <meta charset='utf-8'>
                <meta name='viewport' content='width=device-width, initial-scale=1'>
                <title>ePriTracker</title>
            </head>
            <body style='margin:0;padding:0;background:#f2f4f7;font-family:Arial,Helvetica,sans-serif;color:#344054;'>
                <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='background:#f2f4f7;'>
                    <tr>
                        <td align='center' style='padding:32px 12px;'>
                            <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='max-width:640px;background:#ffffff;border:1px solid #e4e7ec;border-radius:8px;overflow:hidden;'>
                                <tr>
                                    <td style='padding:22px 32px;background:#172b4d;border-bottom:4px solid #b54708;'>
                                        <span style='color:#ffffff;font-size:20px;font-weight:700;letter-spacing:.2px;'>ePriTracker</span>
                                    </td>
                                </tr>
                                <tr>
                                    <td lang='vi' style='padding:30px 32px 28px;'>
                                        <p style='margin:0 0 16px;color:#667085;font-size:11px;font-weight:700;letter-spacing:1px;'>TIẾNG VIỆT</p>
                                        {vietnamese}
                                    </td>
                                </tr>
                                <tr>
                                    <td style='padding:0 32px;'><div style='height:1px;background:#e4e7ec;line-height:1px;'>&nbsp;</div></td>
                                </tr>
                                <tr>
                                    <td lang='en' style='padding:28px 32px 30px;'>
                                        <p style='margin:0 0 16px;color:#667085;font-size:11px;font-weight:700;letter-spacing:1px;'>ENGLISH</p>
                                        {english}
                                    </td>
                                </tr>
                                <tr>
                                    <td style='padding:18px 32px;background:#f8fafc;border-top:1px solid #e4e7ec;'>
                                        <p lang='vi' style='margin:0 0 6px;color:#667085;font-size:12px;line-height:1.5;'>Đây là email tự động từ ePriTracker. Vui lòng không trả lời email này.</p>
                                        <p lang='en' style='margin:0;color:#667085;font-size:12px;line-height:1.5;'>This is an automated email from ePriTracker. Please do not reply to this message.</p>
                                    </td>
                                </tr>
                            </table>
                        </td>
                    </tr>
                </table>
            </body>
            </html>";

        private async Task SendAsync(
            string recipientEmail,
            string recipientName,
            string subject,
            string htmlBody,
            string kind,
            bool required = false,
            bool hideRecipient = false)
        {
            // The SMTP password comes from User Secrets / the "SmtpSettings__Password" environment variable; missing → email sending is skipped (the DB notification is still written)
            if (string.IsNullOrWhiteSpace(_config[ePriTrackerBackend.Extensions.SecretsConfiguration.SmtpPassword]))
            {
                if (required) throw new VerificationEmailException("SMTP is not configured for email verification.");
                _logger.LogWarning("📧 [EMAIL SKIPPED] SmtpSettings:Password is not configured – not sending {Kind} email to {Email}", kind, recipientEmail);
                return;
            }

            bool sendAttempted = false;
            try
            {
                var email = new MimeMessage();
                email.From.Add(new MailboxAddress(_config["SmtpSettings:SenderName"], _config["SmtpSettings:SenderEmail"]));
                email.To.Add(new MailboxAddress(recipientName, recipientEmail));
                email.Subject = subject;
                email.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();

                using var smtp = new SmtpClient();
                await smtp.ConnectAsync(_config["SmtpSettings:Server"], int.Parse(_config["SmtpSettings:Port"]!), SecureSocketOptions.StartTls);
                await smtp.AuthenticateAsync(_config["SmtpSettings:Username"], _config["SmtpSettings:Password"]);
                sendAttempted = true;
                await smtp.SendAsync(email);
                await smtp.DisconnectAsync(true);

                if (hideRecipient)
                    _logger.LogInformation("Password-change email delivered.");
                else
                    _logger.LogInformation("📧 [EMAIL SUCCESS] Sent {Kind} email to {Email}", kind, recipientEmail);
            }
            catch (Exception ex)
            {
                if (hideRecipient)
                    _logger.LogError("Password-change email delivery failed.");
                else
                    _logger.LogError(ex, "❌ [EMAIL ERROR] Failed to send {Kind} email to {Email}", kind, recipientEmail);
                if (required) throw new VerificationEmailException("Could not send verification email.", ex, sendAttempted);
            }
        }
    }
}
