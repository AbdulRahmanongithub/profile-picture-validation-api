using System.Web.Http;

namespace ProfileVerificationApi
{
    public class WebApiApplication : System.Web.HttpApplication
    {
        protected void Application_Start()
        {
            GlobalConfiguration.Configure(WebApiConfig.Register);

            // Load the NSFW and face models once, at start-up (never per request).
            ProfileValidationConfig.Initialize();
        }

        protected void Application_End()
        {
            ProfileValidationConfig.Shutdown();
        }
    }
}
