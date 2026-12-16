namespace papi_status_page.Models
{
    public class PapiServer
    {
        public string Hostname { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string AccessId { get; set; }
        public string AccessKey { get; set; }
        public string StaffDomain { get; set; }
        public string StaffUsername { get; set; }
        public string StaffPassword { get; set; }
        public int DisplayOrder { get; set; } = 99;
    }
}
