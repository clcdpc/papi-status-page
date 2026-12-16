using Clc.Polaris.Api;
using Clc.Polaris.Api.Models;
using Clc.Rest;
using papi_status_page.Models;

namespace papi_status_page.Monitoring
{
    internal interface IPolarisChecks
    {
        IRestResponse<ApiResult> Version();
        IRestResponse<PapiResponseCommon> Validate();
        IRestResponse<OrganizationsGetResult> Organizations();
        IRestResponse<BibSearchResult> Search();
    }

    internal sealed class PolarisChecks : IPolarisChecks
    {
        private readonly PapiServer server;

        public PolarisChecks(PapiServer server)
        {
            this.server = server;
        }

        private PapiClient Client() => new PapiClient
        {
            AccessID = server.AccessId,
            AccessKey = server.AccessKey,
            Hostname = server.Hostname
        };

        public IRestResponse<ApiResult> Version()
        {
            var client = Client();
            if (!string.IsNullOrWhiteSpace(server.StaffUsername))
                client.StaffOverrideAccount = new PolarisUser(server.StaffDomain, server.StaffUsername, server.StaffPassword);
            return client.ApiVersionGet();
        }

        public IRestResponse<PapiResponseCommon> Validate() => Client().ApiKeyValidate();

        public IRestResponse<OrganizationsGetResult> Organizations() => Client().OrganizationsGet(OrganizationType.All);

        public IRestResponse<BibSearchResult> Search() => Client().BibKeywordSearch("dogs");
    }
}
