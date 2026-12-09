using System.Web.Http;

namespace ProfileVerificationApi
{
    public static class WebApiConfig
    {
        public static void Register(HttpConfiguration config)
        {
            // Attribute routes ([RoutePrefix]/[Route]) such as POST api/profile/validate
            config.MapHttpAttributeRoutes();

            config.Routes.MapHttpRoute(
                name: "DefaultApi",
                routeTemplate: "api/{controller}/{id}",
                defaults: new { id = RouteParameter.Optional });

            // JSON only
            config.Formatters.Remove(config.Formatters.XmlFormatter);
        }
    }
}
