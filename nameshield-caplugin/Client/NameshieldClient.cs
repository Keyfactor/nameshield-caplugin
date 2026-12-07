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
			var organizations = await GetAllPages<OrganizationData, Organization>(
				"ssl/v2/organizations",
				"Error retrieving organizations",
				page => page.Organizations,
				page => page.Links?.Next);
			return new ListOrganizationsResponse { Organizations = organizations };
		}

		public async Task<ListProductsResponse> ListProducts()
		{
			var products = await GetAllPages<ProductsData, Product>(
				"ssl/v2/products",
				"Error retrieving product list",
				page => page.Products,
				page => page.Links?.Next);
			return new ListProductsResponse { Products = products };
		}

		/// <summary>
		/// Retrieves every page of a JSON:API list endpoint by following links.next. Only the path and query of
		/// each next link are used, so requests always go to the configured base address (and the API token is
		/// never sent to a host named in a response).
		/// </summary>
		private async Task<List<TItem>> GetAllPages<TPage, TItem>(
			string firstUrl,
			string errorPrefix,
			Func<TPage, List<TItem>> getItems,
			Func<TPage, string> getNextLink)
		{
			var allItems = new List<TItem>();
			var visited = new HashSet<string>();
			string url = firstUrl;

			while (!string.IsNullOrEmpty(url))
			{
				if (!visited.Add(url))
				{
					throw new Exception($"{errorPrefix}: pagination loop detected at {url}");
				}

				using var response = await RestClient.GetAsync(url);
				if (!response.IsSuccessStatusCode)
				{
					throw await CreateApiException(response, errorPrefix);
				}

				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET {url} response: {responseContent}");
				var page = JsonConvert.DeserializeObject<TPage>(responseContent);
				if (page == null)
				{
					break;
				}

				var pageItems = getItems(page);
				if (pageItems != null)
				{
					allItems.AddRange(pageItems);
				}

				string next = getNextLink(page);
				if (string.IsNullOrEmpty(next))
				{
					url = null;
				}
				else if (Uri.TryCreate(next, UriKind.Absolute, out Uri nextUri))
				{
					url = nextUri.PathAndQuery.TrimStart('/');
				}
				else
				{
					url = next.TrimStart('/');
				}
			}

			return allItems;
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

		public async Task<ListOrdersResponse> ListOrders()
		{
			var orders = await GetAllPages<OrdersData, Order>(
				"ssl/v2/orders?page[size]=100",
				"Error retrieving order list",
				page => page.Orders,
				page => page.Links?.Next);
			return new ListOrdersResponse { Orders = orders };
		}

		/// <summary>
		/// Lists the orders of a single certificate. The filter is applied by the server, and again here in case
		/// the server ignores it, so the result only ever contains orders that reference the certificate.
		/// </summary>
		public async Task<ListOrdersResponse> ListOrdersForCertificate(string certificateId)
		{
			var orders = await GetAllPages<OrdersData, Order>(
				$"ssl/v2/orders?page[size]=100&filter[certificate_id]={Uri.EscapeDataString(certificateId)}",
				$"Error retrieving orders for certificate {certificateId}",
				page => page.Orders,
				page => page.Links?.Next);
			return new ListOrdersResponse
			{
				Orders = orders.Where(o => string.Equals(o.Relationships?.Certificate?.Data?.id, certificateId, StringComparison.Ordinal)).ToList()
			};
		}

		/// <summary>
		/// Gets the PEM issued by one specific order. This deliberately does not use orders/{id}/certificate,
		/// which returns the certificate's current PEM rather than the one this order issued.
		/// </summary>
		public async Task<string> GetOrderPem(string orderId)
		{
			using var response = await RestClient.GetAsync($"ssl/v2/orders/{orderId}?fields[order]=pem");
			if (response.IsSuccessStatusCode)
			{
				string responseContent = await response.Content.ReadAsStringAsync();
				Logger.LogTrace($"GET Order PEM response for order {orderId}: {responseContent}");
				var responseObj = JsonConvert.DeserializeObject<OrderData>(responseContent);
				return responseObj?.Order?.Attributes?.Pem;
			}
			else
			{
				throw await CreateApiException(response, $"Error retrieving PEM for order {orderId}");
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
