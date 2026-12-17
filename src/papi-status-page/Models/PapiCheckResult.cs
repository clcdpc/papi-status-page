namespace papi_status_page.Models
{
    public class PapiCheckResult
    {
        public string Name { get; set; }
        public long ResponseTime { get; set; }
        public string Error { get; set; }
        public bool State => Error == null;
        public string DisplayName => Name switch
        {
            "ApiVersionGet" => "API version",
            "ApiKeyValidate" => "API key",
            "OrganizationsGet" => "Organizations",
            "BibKeywordSearch" => "Bib search",
            _ => Name
        };

        public string Message => State ? $"{Name}: OK | {ResponseTime}ms" : $"{Name}: {Error}";
    }
}
