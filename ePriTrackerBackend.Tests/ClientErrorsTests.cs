using ePriTrackerBackend.Controllers;
using Microsoft.AspNetCore.Http;

namespace ePriTrackerBackend.Tests
{
    /// <summary>Business messages reach the client unchanged; internal errors are replaced by a generic sentence.</summary>
    public class ClientErrorsTests
    {
        [Fact]
        public void BusinessErrors_KeepTheirMessage()
        {
            var http = new DefaultHttpContext();
            Assert.Equal("Invalid product link or unsupported platform.", ClientErrors.MessageFor(new Exception("Invalid product link or unsupported platform."), http));
            Assert.Equal("Product link is required. (Parameter 'productLink')", ClientErrors.MessageFor(new ArgumentException("Product link is required.", "productLink"), http));
            Assert.Equal("Could not read product information from this page.", ClientErrors.MessageFor(new InvalidOperationException("Could not read product information from this page."), http));
        }

        [Fact]
        public void InternalErrors_AreHidden()
        {
            var http = new DefaultHttpContext();
            Assert.Equal(ClientErrors.GenericMessage, ClientErrors.MessageFor(new HttpRequestException("Connection refused (api.internal:443)"), http));
            Assert.Equal(ClientErrors.GenericMessage, ClientErrors.MessageFor(new NullReferenceException(), http));
            Assert.Equal(ClientErrors.GenericMessage, ClientErrors.MessageFor(new TimeoutException("SQL Server timeout on server X"), http));
            Assert.Equal(ClientErrors.GenericMessage, ClientErrors.MessageFor(new ArgumentNullException("x"), http));
        }
    }
}
