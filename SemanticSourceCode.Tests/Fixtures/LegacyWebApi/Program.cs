using System.Net;
using System.Web.Http;

namespace Legacy
{
    public static class Program
    {
        public static void Main()
        {
            using (var config = new HttpConfiguration())
            {
                WebApiConfig.Register(config);
                config.EnsureInitialized();
            }
        }

        // Scanner fixture only. Main never sends a request.
        public static void Read()
        {
            var request = (HttpWebRequest)WebRequest.Create("https://example.invalid/api/customer/123");
            request.Method = "GET";
            using (request.GetResponse()) { }
        }

        public static void Remove()
        {
            HttpWebRequest request = WebRequest.CreateHttp("https://example.invalid/api/customer/123");
            request.Method = "DELETE";
            using (request.GetResponse()) { }
        }
    }
}
