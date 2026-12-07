using Keyfactor.AnyGateway.Extensions;
using Keyfactor.Extensions.CAPlugin.Nameshield.API;
using Keyfactor.Extensions.CAPlugin.Nameshield.Client;
using Keyfactor.Extensions.CAPlugin.Nameshield.Models;
using Keyfactor.Logging;
using Keyfactor.PKI.Enums.EJBCA;

using Microsoft.Extensions.Logging;

using Newtonsoft.Json;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Keyfactor.Extensions.CAPlugin.Nameshield
{
	public class NameshieldCAPlugin : IAnyCAPlugin
	{
		private NameshieldConfig _config;
		private readonly ILogger _logger;
		private ICertificateDataReader _certificateDataReader;

		public NameshieldCAPlugin()
		{
			_logger = LogHandler.GetClassLogger<NameshieldCAPlugin>();
		}

		public void Initialize(IAnyCAPluginConfigProvider configProvider, ICertificateDataReader certificateDataReader)
		{
			_certificateDataReader = certificateDataReader;
			string rawConfig = JsonConvert.SerializeObject(configProvider.CAConnectionData);
			_config = JsonConvert.DeserializeObject<NameshieldConfig>(rawConfig);
		}

		public async Task<EnrollmentResult> Enroll(string csr, string subject, Dictionary<string, string[]> san, EnrollmentProductInfo productInfo, RequestFormat requestFormat, EnrollmentType enrollmentType)
		{
			_logger.MethodEntry(LogLevel.Debug);
			EnsureEnabled();
			NameshieldClient client = NameshieldClient.InitializeClient(_config);

			var allProducts = Task.Run(async () => await client.ListProducts()).Result;
			_logger.LogTrace($"Found {allProducts.Products.Count} products");
			string productId = null;
			foreach (var product in allProducts.Products)
			{
				if (string.Equals(product.Attributes.Name, productInfo.ProductID, StringComparison.OrdinalIgnoreCase))
				{
					_logger.LogTrace($"Found {productInfo.ProductID} product, using ID {product.Id}");
					productId = product.Id;
					break;
				}
			}
			if (string.IsNullOrEmpty(productId))
			{
				throw new Exception($"Cannot find product type {productInfo.ProductID} for enrollment");
			}

			string orgId = null;
			if (productInfo.ProductParameters.ContainsKey(Constants.Config.Template.ORGANIZATION_ID) && !string.IsNullOrEmpty(productInfo.ProductParameters[Constants.Config.Template.ORGANIZATION_ID]))
			{
				orgId = productInfo.ProductParameters[Constants.Config.Template.ORGANIZATION_ID];
				_logger.LogTrace($"Using organization ID {orgId}");
			}

			if (string.IsNullOrEmpty(orgId))
			{
				string orgName = null;
				if (productInfo.ProductParameters.ContainsKey(Constants.Config.Template.ORGANIZATION) && !string.IsNullOrEmpty(productInfo.ProductParameters[Constants.Config.Template.ORGANIZATION]))
				{
					orgName = productInfo.ProductParameters[Constants.Config.Template.ORGANIZATION];
				}
				else
				{
					orgName = ParseSubject(subject, "O=");
				}
				var organizations = Task.Run(async () => await client.ListOrganizations()).Result;
				_logger.LogTrace($"Found {organizations.Organizations.Count} organizations");
				foreach (var organization in organizations.Organizations)
				{
					if (string.Equals(organization.Attributes.Name, orgName, StringComparison.OrdinalIgnoreCase))
					{
						_logger.LogTrace($"Found organization with name {orgName}, using ID {organization.Id}");
						orgId = organization.Id;
						break;
					}
				}
			}

			if (string.IsNullOrEmpty(orgId))
			{
				throw new Exception($"No organization provided in attributes or subject that matches an organization in the Nameshield account");
			}
			var lifetime = GetRequiredParameter(productInfo, Constants.Config.Template.LIFETIME);

			CertificateRequest request = new CertificateRequest();
			request.data.type = "order";
			
			request.data.attributes.csr = csr;
			request.data.attributes.duration = lifetime;
			request.data.relationships.product.data.type = "product";
			request.data.relationships.product.data.id = productId;
			request.data.relationships.organization.data.type = "organization";
			request.data.relationships.organization.data.id = orgId;

			string orderAction = "create";
			// Determine if we should do a renew or a reissue
			if (enrollmentType == EnrollmentType.RenewOrReissue)
			{
				string priorCertSnString = GetRequiredParameter(productInfo, "PriorCertSN");
				var priorCertReqID = await _certificateDataReader.GetRequestIDBySerialNumber(priorCertSnString);
				if (string.IsNullOrEmpty(priorCertReqID))
				{
					throw new Exception($"Cannot find prior certificate with serial number {priorCertSnString}.");
				}

				string certId = priorCertReqID.Split('-')[0];

				var certResponse = Task.Run(async () => await client.GetCertificate(certId)).Result;
				// Default to reissue: a certificate with no (or unparseable) can_renew_at cannot be renewed yet.
				orderAction = "reissue";
				string canRenewAtRaw = certResponse.Certificate.Attributes.CanRenewAt;
				if (!string.IsNullOrEmpty(canRenewAtRaw))
				{
					if (DateTimeOffset.TryParse(canRenewAtRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset canRenewAt))
					{
						if (canRenewAt <= DateTimeOffset.UtcNow)
						{
							orderAction = "renew";
						}
					}
					else
					{
						_logger.LogWarning($"Could not parse can_renew_at value '{canRenewAtRaw}' for certificate {certId}; defaulting to reissue.");
					}
				}

				if (orderAction == "reissue")
				{
					// Refuse to reissue when the certificate's product does not allow it (accept_reissue is false).
					var priorCertProduct = Task.Run(async () => await client.GetCertificateProduct(certId)).Result;
					var priorProductAttributes = priorCertProduct.CertificateProduct?.Attributes;
					if (priorProductAttributes?.CanReissue == false)
					{
						throw new Exception($"Cannot reissue certificate {certId} (serial {priorCertSnString}): product {priorProductAttributes.Name} does not accept reissue (accept_reissue is false).");
					}
				}

				request.data.relationships.certificate.data.type = "certificate";
				request.data.relationships.certificate.data.id = certId;
			}

			request.data.attributes.action = orderAction;

			var response = Task.Run(async () => await client.RequestCertificate(request)).Result;

			var status = response.Order?.Attributes?.Status;
			if (string.IsNullOrEmpty(status))
			{
				throw new Exception($"Nameshield returned an order without a status for subject {subject}");
			}

			if (string.Equals(status, "rejected", StringComparison.OrdinalIgnoreCase))
			{
				throw new Exception($"Certificate request for subject {subject} was rejected");
			}
			int time = 1;
			while (string.Equals(status, "checked_out", StringComparison.OrdinalIgnoreCase) && time <= 10)
			{
				_logger.LogTrace($"Cert request returned CHECKED_OUT status, rechecking in 5 seconds. Pickup attempt {time} of 10");
				// Sleep for 5 seconds then try again, up to a max of 10 tries
				Thread.Sleep(5000);
				time++;
				response = Task.Run(async () => await client.GetOrderDetails(response.Order.Id)).Result;
				status = response.Order.Attributes.Status;
			}

			string orderCertId = response.Order.Relationships?.Certificate?.Data?.id;
			if (string.IsNullOrEmpty(orderCertId))
			{
				throw new Exception($"Nameshield order {response.Order.Id} for subject {subject} did not reference a certificate.");
			}

			if (!string.Equals(status, "delivered", StringComparison.OrdinalIgnoreCase))
			{
				_logger.LogTrace($"Cert request submitted successfully but not delivered, will be picked up by a future sync once it is issued.");
				return new EnrollmentResult
				{
					CARequestID = orderCertId,
					Status = (int)EndEntityStatus.EXTERNALVALIDATION,
					StatusMessage = "Certificate is pending issuance and will be picked up by a future sync."
				};
			}
			_logger.LogTrace($"Certificate enrolled successfully");

			//Use placeholder for the serial number part of the req ID, which will be retrieved by GetSingleRecord.
			var reqId = $"{orderCertId}-XXXXXXXX";
			var cert = GetSingleRecord(reqId).Result;
			
			return new EnrollmentResult
			{
				CARequestID = cert.CARequestID,
				Certificate = cert.Certificate,
				Status = cert.Status,
				StatusMessage = $"Successfully enrolled for certificate {subject}"
			};
		}
		
		public Dictionary<string, PropertyConfigInfo> GetCAConnectorAnnotations()
		{
			return new Dictionary<string, PropertyConfigInfo>()
			{
				[Constants.Config.CA.API_URL] = new PropertyConfigInfo()
				{
					Comments = "The base URL to send API requests to. Standard URLs are https://api.nameshield.net/ for production environment, and https://ote-api.nameshield.net/ for test and development. The URL must use https; http URLs are rejected so the API token is never sent in cleartext",
					Hidden = false,
					DefaultValue = "https://ote-api.nameshield.net/",
					Type = "String"
				},
				[Constants.Config.CA.API_TOKEN] = new PropertyConfigInfo()
				{
					Comments = "The Bearer token to use to authenticate to the Nameshield API",
					Hidden = true,
					DefaultValue = "",
					Type = "String"
				},
				[Constants.Config.CA.ENABLED] = new PropertyConfigInfo()
				{
					Comments = "Flag to Enable or Disable gateway functionality. Disabling is primarily used to allow creation of the CA prior to configuration information being available.",
					Hidden = false,
					DefaultValue = true,
					Type = "Boolean"
				}
			};
		}

		public List<string> GetProductIds()
		{
			if (!_config.Enabled)
			{
				_logger.LogWarning("The CA is currently in the Disabled state. Returning no product IDs.");
				return new List<string>();
			}
			NameshieldClient client = NameshieldClient.InitializeClient(_config);

			var productList = Task.Run(async () => await client.ListProducts()).Result;

			List<string> productIDs = new List<string>();
			foreach (var product in productList.Products)
			{
				productIDs.Add(product.Attributes.Name);
			}
			return productIDs;
		}

		public async Task<AnyCAPluginCertificate> GetSingleRecord(string caRequestID)
		{
			EnsureEnabled();
			NameshieldClient client = NameshieldClient.InitializeClient(_config);
			var idParts = caRequestID.Split('-').ToList();
			// A request ID with no serial part belongs to an order that was not yet delivered when it was enrolled.
			bool awaitingDelivery = idParts.Count == 1;
			string certId = idParts[0];
			var cert = Task.Run(async () => await client.GetCertificate(certId)).Result;

			int status = ConvertToKeyfactorStatus(cert.Certificate.Attributes.Status, certId);
			if (awaitingDelivery && status == (int)EndEntityStatus.EXTERNALVALIDATION)
			{
				_logger.LogInformation($"Order {caRequestID} is still awaiting delivery. It will be picked up by a future sync once it is issued.");
				return new AnyCAPluginCertificate()
				{
					CARequestID = caRequestID,
					Status = status
				};
			}

			var certProduct = Task.Run(async () => await client.GetCertificateProduct(certId)).Result;

			return new AnyCAPluginCertificate()
			{
				CARequestID = $"{cert.Certificate.Id}-{cert.Certificate.Attributes.Serial}",
				ProductID = certProduct.CertificateProduct.Attributes.Name,
				Status = status,
				Certificate = cert.Certificate.Attributes.Pem,
				RevocationDate = (status == (int)EndEntityStatus.REVOKED) ? DateTime.UtcNow : null
			};
		}

		public Dictionary<string, PropertyConfigInfo> GetTemplateParameterAnnotations()
		{
			return new Dictionary<string, PropertyConfigInfo>()
			{
				[Constants.Config.Template.ORGANIZATION_ID] = new PropertyConfigInfo()
				{
					Comments = "If you know your organization's ID in nameshield, you can supply that here and that will be used as the organization regardless of what values exist in the request or the Organization field",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[Constants.Config.Template.ORGANIZATION] = new PropertyConfigInfo()
				{
					Comments = "If OrganizationId is empty, and an organization name is provided here, the Nameshield gateway will use that name to do organization lookups when enrolling. If neither OrganizationId nor Organization is supplied, the gateway will use whatever is in the O= field of the request subject.",
					Hidden = false,
					DefaultValue = "",
					Type = "String"
				},
				[Constants.Config.Template.LIFETIME] = new PropertyConfigInfo()
				{
					Comments = "REQUIRED:The lifetime of the certificate to be issued. This should be a string in the format recognized by Nameshield (e.g. 1 year, etc.)",
					Hidden = false,
					DefaultValue = "1 year",
					Type = "String"
				}
			};
		}

		public async Task Ping()
		{
			_logger.MethodEntry(LogLevel.Debug);
			if (!_config.Enabled)
			{
				_logger.LogWarning($"The CA is currently in the Disabled state. It must be Enabled to perform operations. Skipping connectivity test...");
				_logger.MethodExit(LogLevel.Debug);
				return;
			}

			try
			{
				_logger.LogDebug("Attempting to ping Nameshield API");
				var client = NameshieldClient.InitializeClient(_config);
				_ = Task.Run(async () => await client.ListOrganizations()).Result;
			}
			catch (Exception ex)
			{
				_logger.LogError($"There was an error contacting Nameshield: {ex.Message}");
				throw new Exception($"There was an error contacting Nameshield: {ex.Message}", ex);
			}
		}

		public async Task<int> Revoke(string caRequestID, string hexSerialNumber, uint revocationReason)
		{
			EnsureEnabled();
			NameshieldClient client = NameshieldClient.InitializeClient(_config);

			var response = Task.Run(async () => await client.RevokeCertificate(hexSerialNumber)).Result;

			if (response)
			{
				return (int)EndEntityStatus.REVOKED;
			}
			return -1;
		}

		public async Task Synchronize(BlockingCollection<AnyCAPluginCertificate> blockingBuffer, DateTime? lastSync, bool fullSync, CancellationToken cancelToken)
		{
			if (!_config.Enabled)
			{
				_logger.LogWarning("The CA is currently in the Disabled state. Skipping synchronization.");
				blockingBuffer.CompleteAdding();
				return;
			}
			NameshieldClient client = NameshieldClient.InitializeClient(_config);

			// Always complete the buffer, even on failure or cancellation, so the consumer never waits forever.
			try
			{
				var certs = Task.Run(async () => await client.ListCertificates()).Result;
				int added = 0;
				int failed = 0;
				string firstError = null;

				foreach (var cert in certs.Certificates)
				{
					cancelToken.ThrowIfCancellationRequested();
					try
					{
						int status = ConvertToKeyfactorStatus(cert.Attributes.Status, cert.Id);
						if (status == (int)EndEntityStatus.EXTERNALVALIDATION)
						{
							_logger.LogInformation($"Cert request with cert ID {cert.Id} is still waiting for issuance.");
							continue;
						}
						if (string.IsNullOrEmpty(cert.Attributes.Pem))
						{
							_logger.LogInformation($"Cert request with cert ID {cert.Id} has no PEM data. Skipping...");
							continue;
						}

						// Only fetch the product for certificates we will actually return.
						var certProduct = Task.Run(async () => await client.GetCertificateProduct(cert.Id)).Result;
				
						var newCert = new AnyCAPluginCertificate()
						{
							CARequestID = $"{cert.Id}-{cert.Attributes.Serial}",
							OldCARequestID = $"{cert.Id}",
							ProductID = certProduct.CertificateProduct.Attributes.Name,
							Status = status,
							Certificate = cert.Attributes.Pem,
							RevocationDate = (status == (int)EndEntityStatus.REVOKED) ? DateTime.UtcNow : null
						};

						blockingBuffer.Add(newCert);
						added++;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						// One bad certificate (e.g. an unknown status) must not abort the whole sync.
						failed++;
						firstError ??= ex.Message;
						_logger.LogError($"Skipping certificate {cert.Id} during synchronization: {ex.Message}");
					}
				}

				_logger.LogInformation($"Synchronization finished: {added} certificate(s) returned, {failed} failed.");
				if (failed > 0 && added == 0)
				{
					// Nothing succeeded, so this looks like a systemic problem rather than one bad certificate.
					throw new Exception($"Synchronization failed for all {failed} certificate(s) it attempted. First error: {firstError}");
				}
			}
			finally
			{
				blockingBuffer.CompleteAdding();
			}
		}

		public async Task ValidateCAConnectionInfo(Dictionary<string, object> connectionInfo)
		{
			_logger.MethodEntry(LogLevel.Debug);
			List<string> errors = new List<string>();
			errors.Add(ValidateConfigurationKey(connectionInfo, Constants.Config.CA.API_URL));
			errors.Add(ValidateConfigurationKey(connectionInfo, Constants.Config.CA.API_TOKEN));
			if (connectionInfo.TryGetValue(Constants.Config.CA.API_URL, out object apiUrlValue)
				&& !string.IsNullOrWhiteSpace(apiUrlValue?.ToString())
				&& !(Uri.TryCreate(apiUrlValue.ToString(), UriKind.Absolute, out Uri apiUri) && apiUri.Scheme == Uri.UriSchemeHttps))
			{
				errors.Add($"{Constants.Config.CA.API_URL} must be an absolute https:// URL so the API token is not sent in cleartext");
			}

			_logger.MethodExit(LogLevel.Debug);
			if (errors.Any(s => !string.IsNullOrEmpty(s)))
			{
				throw new Exception(string.Join("|", errors.Where(s => !string.IsNullOrEmpty(s))));
			}
		}

		public async Task ValidateProductInfo(EnrollmentProductInfo productInfo, Dictionary<string, object> connectionInfo)
		{
			_logger.MethodEntry(LogLevel.Debug);
			string rawConfig = JsonConvert.SerializeObject(connectionInfo);
			var parsedConfig = JsonConvert.DeserializeObject<NameshieldConfig>(rawConfig);
			NameshieldClient localClient = NameshieldClient.InitializeClient(parsedConfig);

			var productList = Task.Run(async () => await localClient.ListProducts()).Result;

			Product foundProduct = null;
			foreach (var product in productList.Products)
			{
				if (string.Equals(product.Attributes.Name, productInfo.ProductID, StringComparison.OrdinalIgnoreCase))
				{
					foundProduct = product;
					break;
				}
			}

			if (foundProduct == null)
			{
				throw new Exception($"Product ID {productInfo.ProductID} was not found in the list of valid products.");
			}
			string lifetime = GetRequiredParameter(productInfo, Constants.Config.Template.LIFETIME);

			if (foundProduct.Attributes.Durations == null || foundProduct.Attributes.Durations.Count == 0)
			{
				_logger.LogWarning($"Product ID {productInfo.ProductID} does not list allowed durations; skipping lifetime validation.");
				return;
			}

			bool allowedDuration = false;
			foreach (var duration in foundProduct.Attributes.Durations)
			{
				if (string.Equals(duration, lifetime, StringComparison.OrdinalIgnoreCase))
				{
					allowedDuration = true;
					break;
				}
			}
			if (!allowedDuration)
			{
				throw new Exception($"Product ID {productInfo.ProductID} has an invalid lifetime value {lifetime}. Valid values for this product are: {string.Join(',', foundProduct.Attributes.Durations)}");
			}
		}

		private void EnsureEnabled()
		{
			if (!_config.Enabled)
			{
				throw new Exception("The CA is currently in the Disabled state. It must be Enabled to perform operations.");
			}
		}

		private static string GetRequiredParameter(EnrollmentProductInfo productInfo, string key)
		{
			if (productInfo.ProductParameters == null
				|| !productInfo.ProductParameters.TryGetValue(key, out string value)
				|| string.IsNullOrWhiteSpace(value))
			{
				throw new Exception($"Product ID {productInfo.ProductID} is missing a required {key} value");
			}
			return value;
		}

		private static string ValidateConfigurationKey(Dictionary<string, object> connectionInfo, string key)
		{
			if (!connectionInfo.TryGetValue(key, out object tempValue) || string.IsNullOrWhiteSpace(tempValue?.ToString()))
			{
				return $"{key} is a required configuration value";
			}

			return string.Empty;
		}

		private static int ConvertToKeyfactorStatus(string status, string certId)
		{
			switch ((status ?? string.Empty).ToUpperInvariant())
			{
				case "ACTIVE":
				case "EXPIRED":
				case "DO_NOT_RENEW":
				case "TRANSFERRED":
					return (int)EndEntityStatus.GENERATED;

				case "WAITING":
					return (int)EndEntityStatus.EXTERNALVALIDATION;

				case "REVOKED":
					return (int)EndEntityStatus.REVOKED;

				default:
					throw new Exception($"Request ID {certId} has unknown status {status}");
			}
		}

		private static string ParseSubject(string subject, string rdn, bool required = true)
		{
			string escapedSubject = subject.Replace("\\,", "|");
			string rdnString = escapedSubject.Split(',').ToList().Where(x => x.Contains(rdn)).FirstOrDefault();

			if (!string.IsNullOrEmpty(rdnString))
			{
				return rdnString.Replace(rdn, "").Replace("|", ",").Trim();
			}
			else if (required)
			{
				throw new Exception($"The request is missing a {rdn} value");
			}
			else
			{
				return null;
			}
		}
	}
}
