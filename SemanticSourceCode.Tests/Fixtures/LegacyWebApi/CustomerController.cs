using System.Web.Http;

namespace Legacy
{
    public class CustomerController : ApiController
    {
        public string Get() => "Customers";
        public string Get(int id) => id.ToString();
        public void Delete(int id) { }
    }
}
