using Keyfactor.Extensions.CAPlugin.Nameshield.API;
using Keyfactor.Extensions.CAPlugin.Nameshield.Models;
using Keyfactor.Logging;

using Microsoft.Extensions.Logging;

using Newtonsoft.Json;

using Org.BouncyCastle.Security;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Keyfactor.Extensions.CAPlugin.Nameshield.Client
{
	public class NameshieldClient
	{
		private static ILogger Logger => LogHandler.GetClassLogger<NameshieldClient>();

		// Shared across clients; recycling connections periodically lets DNS changes take effect.
		private static readonly SocketsHttpHandler SharedHandler = new SocketsHttpHandler
		{
			PooledConnectionLifetime = TimeSpan.FromMinutes(5)
		};

		private HttpClient RestClient { get; }

		public NameshieldClient(HttpClient client)
		{
			RestClient = client;
		}

		public async Task<ListOrganizationsResponse> ListOrganizations()
		{
			var response = await RestClient.GetAsync("ssl/v2/organizations");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Organizations response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<OrganizationData> (responseContent);
				return new ListOrganizationsResponse { Organizations = responseObj.Organizations };
			}
			else
			{
				throw await CreateApiException(response, "Error retrieving organizations");
			}
		}

		public async Task<ListProductsResponse> ListProducts()
		{
			var response = await RestClient.GetAsync("ssl/v2/products");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Products response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<ProductsData>(responseContent);
				return new ListProductsResponse { Products = responseObj.Products };
			}
			else
			{
				throw await CreateApiException(response, "Error retrieving product list");
			}
		}

		public async Task<ListCertificatesResponse> ListCertificates()
		{
			string url = "ssl/v2/certificates?fields[certificate]=status,serial,pem";
			var response = await RestClient.GetAsync(url);
			List<Certificate> certList = new List<Certificate>();
			do
			{
				if (response.IsSuccessStatusCode)
				{
					string responseContent = await response.Content.ReadAsStringAsync();
					Logger.LogTrace($"GET Certificates response: {responseContent}");
					var responseObj = JsonConvert.DeserializeObject<CertificatesData>(responseContent);
					if (responseObj.Certificates != null)
					{
						certList.AddRange(responseObj.Certificates);
					}
					if (!string.IsNullOrEmpty(responseObj.Links?.Next))
					{
						Uri uri = new Uri(responseObj.Links.Next);
						url = uri.PathAndQuery.Substring(1); // remove the leading /
						response = await RestClient.GetAsync(url);
					}
					else
					{
						url = null;
					}
				}
				else
				{
					throw await CreateApiException(response, "Error retrieving certificate list");
				}
			} while (!string.IsNullOrEmpty(url));
			return new ListCertificatesResponse { Certificates = certList };
		}

		public async Task<GetCertificateResponse> GetCertificate(string ID)
		{
			var response = await RestClient.GetAsync($"ssl/v2/certificates/{ID}?fields[certificate]=status,serial,pem,validity_end,can_renew_at");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Certificate response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<CertificateData>(responseContent);
				return new GetCertificateResponse { Certificate = responseObj.Certificate };
			}
			else
			{
				throw await CreateApiException(response, "Error retrieving certificate");
			}
		}

		public async Task<GetCertificateProductResponse> GetCertificateProduct(string ID)
		{
			var response = await RestClient.GetAsync($"ssl/v2/certificates/{ID}/product");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Certificate Product response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<CertificateProductData>(responseContent);
				return new GetCertificateProductResponse { CertificateProduct = responseObj.CertificateProduct };
			}
			else
			{
				throw await CreateApiException(response, "Error retrieving certificate product");
			}
		}

		public async Task<RequestCertificateResponse> RequestCertificate(CertificateRequest req)
		{
			var body = req.GetOrderData();
			var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
			var response = await RestClient.PostAsync("ssl/v2/orders", content);
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"POST Order response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<OrderData>(responseContent); ;
				return new RequestCertificateResponse { Order = responseObj.Order };
			}
			else
			{
				throw await CreateApiException(response, "Error requesting certificate");
			}
		}

		public async Task<RequestCertificateResponse> GetOrderDetails(string reqId)
		{
			var response = await RestClient.GetAsync($"ssl/v2/orders/{reqId}");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Order Details response: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<OrderData>(responseContent);
				return new RequestCertificateResponse { Order = responseObj.Order };
			}
			else
			{
				throw await CreateApiException(response, "Error pulling order details");
			}
		}

		public async Task<bool> RevokeCertificate(string serialNum)
		{
			var response = await RestClient.PostAsync($"ssl/v2/certificates/{serialNum}/revoke", null);
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"POST Revoke response: {responseContent}");
				return true;
			}
			else
			{
				throw await CreateApiException(response, "Error revoking certificate");
			}
		}

		/// <summary>
		/// Builds an exception for a failed API call. Uses the API's error list when the body is the documented
		/// JSON error shape; otherwise falls back to the HTTP status so a non-JSON body (e.g. an HTML 502 page)
		/// doesn't hide the real failure behind a parsing exception.
		/// </summary>
		private static async Task<Exception> CreateApiException(HttpResponseMessage response, string prefix)
		{
			string statusText = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim();
			string body = null;
			try
			{
				body = await response.Content.ReadAsStringAsync();
				var errors = JsonConvert.DeserializeObject<ErrorData>(body);
				if (errors?.Errors != null && errors.Errors.Count > 0)
				{
					string details = string.Join("; ", errors.Errors.Select(e => $"{e.Title} | {e.Detail}"));
					return new Exception($"{prefix}: {details} ({statusText})");
				}
			}
			catch (Newtonsoft.Json.JsonException ex)
			{
				Logger.LogDebug($"Could not parse error response body as JSON: {ex.Message}");
			}

			if (!string.IsNullOrEmpty(body))
			{
				Logger.LogTrace($"Unparsed error response body: {body}");
			}
			return new Exception($"{prefix}: {statusText}");
		}

		public static NameshieldClient InitializeClient(NameshieldConfig config)
		{
			Logger.MethodEntry(LogLevel.Debug);

			string apiEndpoint = config?.ApiUrl;
			if (string.IsNullOrWhiteSpace(apiEndpoint))
			{
				throw new Exception("ApiUrl is not configured");
			}
			if (!apiEndpoint.EndsWith("/"))
			{
				apiEndpoint += "/";
			}

			Uri baseUri = new Uri(apiEndpoint, UriKind.Absolute);
			if (baseUri.Scheme != Uri.UriSchemeHttps)
			{
				throw new Exception($"ApiUrl must use https. Refusing to send the API token to {baseUri.Scheme}://{baseUri.Authority}");
			}

			// Reuse one pooled handler so each call doesn't open (and leak) its own sockets.
			HttpClient restClient = new HttpClient(SharedHandler, disposeHandler: false)
			{
				BaseAddress = baseUri
			};

			restClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $"{config.ApiToken}");

			Logger.MethodExit(LogLevel.Debug);
			return new NameshieldClient(restClient);
		}
	}
}
