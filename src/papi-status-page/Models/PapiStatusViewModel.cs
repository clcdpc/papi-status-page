using System.Collections.Generic;
using System.Linq;

namespace papi_status_page.Models
{
    public class PapiStatusViewModel
    {
        public string Name { get; set; }
        public string Version { get; set; } = "N/A";
        public List<PapiCheckResult> Checks { get; } = new List<PapiCheckResult>();
        public bool State => Checks.Count > 0 && Checks.All(check => check.State);
    }
}
