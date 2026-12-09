using System;
using System.Diagnostics;
using System.IO;
using System.Web.Configuration;
using System.Web.Hosting;

namespace ProfileVerificationApi.Infrastructure
{
    /// <summary>
    /// Thin logging wrapper over System.Diagnostics.Trace so the feature has no logging-library dependency.
    /// Messages go to the Visual Studio Output window and, if ProfileValidation:LogFile is set, to that file.
    /// To use log4net / NLog / Serilog instead, change the three public methods.
    /// </summary>
    public static class ValidationLog
    {
        private const string Prefix = "[ProfileValidation] ";

        static ValidationLog()
        {
            try
            {
                string configured = WebConfigurationManager.AppSettings["ProfileValidation:LogFile"];
                if (string.IsNullOrWhiteSpace(configured)) return;

                string path = configured.StartsWith("~/", StringComparison.Ordinal)
                    ? HostingEnvironment.MapPath(configured)
                    : configured;
                if (path == null) return;

                Directory.CreateDirectory(Path.GetDirectoryName(path));
                Trace.Listeners.Add(new TextWriterTraceListener(path, "profileValidationLog"));
                Trace.AutoFlush = true;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning(Prefix + "Could not open log file: " + ex.Message);
            }
        }

        public static void Info(string message)
        {
            Trace.TraceInformation(Stamp() + message);
        }

        public static void Warn(string message)
        {
            Trace.TraceWarning(Stamp() + message);
        }

        public static void Error(string message, Exception ex = null)
        {
            Trace.TraceError(Stamp() + message + (ex != null ? Environment.NewLine + ex : string.Empty));
        }

        private static string Stamp()
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + Prefix;
        }
    }
}
