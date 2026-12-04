using ePriTrackerBackend.Services.Notification;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>Emails sent from background jobs do not know the user's chosen language → always contain both English and Vietnamese.</summary>
    public class BilingualEmailTests
    {
        [Fact]
        public void PriceDrop_HasEnglishAndVietnamese_WithBothPriceFormats()
        {
            var (subject, html) = EmailService.BuildPriceDropEmail("Khôi", "iPhone 17", 1_500_000m, 1_600_000m, "https://tiki.vn/p.html");

            Assert.Equal("[ePriTracker] Giá mục tiêu đã đạt: iPhone 17 | Price target reached", subject);
            Assert.Contains("Sản phẩm bạn đang theo dõi vừa đạt mức giá mục tiêu đã thiết lập.", html);
            Assert.Contains("A product you are tracking has reached the price target you set.", html);
            Assert.Contains("1,500,000 ₫", html); // English part
            Assert.Contains("1.500.000 ₫", html); // Vietnamese part
            Assert.Contains("Xem sản phẩm", html);
            Assert.Contains("View product", html);
            AssertVietnameseAppearsFirst(html);
        }

        [Fact]
        public void Delisted_HasEnglishAndVietnamese_MissingPriceAndName()
        {
            var (subject, html) = EmailService.BuildDelistedEmail("", "Laptop", null, "https://cellphones.com.vn/x.html");

            Assert.Equal("[ePriTracker] Sản phẩm không còn khả dụng: Laptop | Product unavailable", subject);
            Assert.Contains("Kính chào Qu&#253; kh&#225;ch,", html);
            Assert.Contains("Dear Customer,", html);
            Assert.Contains("Not recorded", html);
            Assert.Contains("Chưa ghi nhận", html);
            Assert.Contains("trang sản phẩm không còn truy cập được", html);
            AssertVietnameseAppearsFirst(html);
        }

        [Fact]
        public void ProductNameFromPlatform_IsHtmlEncoded()
        {
            var (_, html) = EmailService.BuildPriceDropEmail("A", "<script>alert(1)</script>", 1, 2, "https://x\" onclick=\"y");

            Assert.DoesNotContain("<script>", html);
            Assert.Contains("&lt;script&gt;", html);
            Assert.DoesNotContain("\" onclick=\"", html);
        }

        [Fact]
        public void OtpEmails_AreProfessionalBilingualAndShowVietnameseFirst()
        {
            var emails = new[]
            {
                EmailService.BuildVerificationEmail("012345"),
                EmailService.BuildPasswordSetupEmail("012345"),
                EmailService.BuildPasswordChangeEmail("012345")
            };

            foreach (var email in emails)
            {
                Assert.Contains("012345", email.Html);
                Assert.Contains("TIẾNG VIỆT", email.Html);
                Assert.Contains("ENGLISH", email.Html);
                AssertVietnameseAppearsFirst(email.Html);
            }

            Assert.Contains("Xác thực địa chỉ email", emails[0].Html);
            Assert.Contains("Thiết lập mật khẩu", emails[1].Html);
            Assert.Contains("Xác nhận yêu cầu đổi mật khẩu", emails[2].Html);
            Assert.Contains("mật khẩu hiện tại chưa bị thay đổi", emails[2].Html);
        }

        [Fact]
        public void ProductEmail_DoesNotRenderNonHttpLinks()
        {
            var (_, html) = EmailService.BuildPriceDropEmail("A", "Product", 1, 2, "javascript:alert(1)");

            Assert.DoesNotContain("href=", html);
        }

        private static void AssertVietnameseAppearsFirst(string html)
        {
            int vietnamesePosition = html.IndexOf("<td lang='vi'", StringComparison.Ordinal);
            int englishPosition = html.IndexOf("<td lang='en'", StringComparison.Ordinal);
            Assert.True(vietnamesePosition >= 0 && englishPosition > vietnamesePosition);
        }
    }
}
