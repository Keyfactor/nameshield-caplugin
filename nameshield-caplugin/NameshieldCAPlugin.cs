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
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace Keyfactor.Extensions.CAPlugin.Nameshield
{
	public class NameshieldCAPlugin : IAnyCAPlugin
	{
		private static readonly TimeSpan IncrementalSyncOverlap = TimeSpan.FromMinutes(5);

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
			Product requestedProduct = null;
			foreach (var product in allProducts.Products)
			{
				if (string.Equals(product.Attributes.Name, productInfo.ProductID, StringComparison.OrdinalIgnoreCase))
				{
					_logger.LogTrace($"Found {productInfo.ProductID} product, using ID {product.Id}");
					productId = product.Id;
					requestedProduct = product;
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
			string duration = DetermineDuration(requestedProduct, productInfo);

			// Fully qualified: System.Security.Cryptography.X509Certificates also defines a CertificateRequest.
			Keyfactor.Extensions.CAPlugin.Nameshield.API.CertificateRequest request = new Keyfactor.Extensions.CAPlugin.Nameshield.API.CertificateRequest();
			request.data.type = "order";
			
			request.data.attributes.csr = csr;
			request.data.attributes.duration = duration;
			request.data.relationships.product.data.type = "product";
			request.data.relationships.product.data.id = productId;
			request.data.relationships.organization.data.type = "organization";
			request.data.relationships.organization.data.id = orgId;

			string orderAction;
			if (enrollmentType == EnrollmentType.New)
			{
				orderAction = "create";
			}
			else
			{
				// Any other enrollment type (Renew, Reissue, RenewOrReissue) acts on an existing certificate, so a new
				// certificate is only ever created when the type is explicitly New. Determine renew vs reissue.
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
				// Still pending: report that, keeping the request ID unchanged, instead of failing. A future sync
				// returns the certificate once it is issued.
				_logger.LogInformation($"Order {caRequestID} is still awaiting delivery. It will be picked up by a future sync once it is issued.");
				return new AnyCAPluginCertificate()
				{
					CARequestID = caRequestID,
					Status = status
				};
			}

			var certProduct = Task.Run(async () => await client.GetCertificateProduct(certId)).Result;

			// The revocation date is the creation time of the certificate's revoke order. If it cannot be
			// determined it is left empty rather than guessed.
			DateTime? revocationDate = null;
			if (status == (int)EndEntityStatus.REVOKED)
			{
				try
				{
					var certOrders = Task.Run(async () => await client.ListOrdersForCertificate(certId)).Result.Orders;
					if (GetRevocationDates(certOrders).TryGetValue(certId, out DateTime revokedAt))
					{
						revocationDate = revokedAt;
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					_logger.LogWarning($"Could not determine the revocation date for certificate {certId}: {ex.Message}");
				}
			}

			return new AnyCAPluginCertificate()
			{
				CARequestID = $"{cert.Certificate.Id}-{cert.Certificate.Attributes.Serial}",
				ProductID = certProduct.CertificateProduct.Attributes.Name,
				Status = status,
				Certificate = cert.Certificate.Attributes.Pem,
				RevocationDate = revocationDate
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
					Comments = "The lifetime of the certificate to be issued. This should be a string in the format recognized by Nameshield (e.g. 1 year, etc.). If the product allows only one duration, that duration is used and this value is not needed. If the product allows several, this value is required and must match one of them.",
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
				// Each order issues its own PEM (create, renew and reissue orders for one certificate differ),
				// so the sync is driven by orders and each order is associated with its certificate.
				var orders = Task.Run(async () => await client.ListOrders()).Result.Orders ?? new List<Order>();
				_logger.LogDebug($"Found {orders.Count} orders to synchronize");

				// Incremental sync: only orders created or updated after lastSync are processed. A full sync, or
				// an incremental sync with no previous sync time, processes every order.
				DateTimeOffset? changedSince = null;
				if (!fullSync && lastSync.HasValue)
				{
					DateTime lastSyncUtc = lastSync.Value.Kind == DateTimeKind.Local
						? lastSync.Value.ToUniversalTime()
						: DateTime.SpecifyKind(lastSync.Value, DateTimeKind.Utc);
					// Look back slightly before lastSync so an order created or updated while the previous sync was
					// running is not missed. Re-synchronizing an order is harmless, so a small overlap is safe.
					changedSince = new DateTimeOffset(lastSyncUtc) - IncrementalSyncOverlap;
					_logger.LogInformation($"Incremental synchronization of orders created or updated after {changedSince:O} (last sync {lastSyncUtc:O} minus {IncrementalSyncOverlap.TotalMinutes} minute overlap)");
				}
				else
				{
					_logger.LogInformation("Full synchronization of all orders");
				}

				// A revoke order never produces a certificate itself, but it changes the status of the certificate it
				// belongs to. When one is new, every order of that certificate is re-synchronized so the revocation is seen.
				var revokedSinceCertIds = new HashSet<string>();
				if (changedSince.HasValue)
				{
					foreach (var order in orders)
					{
						string revokedCertId = order.Relationships?.Certificate?.Data?.id;
						if (!string.IsNullOrEmpty(revokedCertId)
							&& string.Equals(order.Attributes?.Action, "revoke", StringComparison.OrdinalIgnoreCase)
							&& IsOrderChangedSince(order, changedSince.Value))
						{
							revokedSinceCertIds.Add(revokedCertId);
						}
					}
				}
				int unchanged = 0;

				// Revocation dates come from the revoke orders (taken from the full order list, so they are known
				// even when the revoke order is older than lastSync). No revoke order means no revocation date.
				var revocationDates = GetRevocationDates(orders);

				// Certificate details (status and current serial) fetched on demand and cached by Nameshield
				// certificate ID, so several orders for one certificate share a single lookup.
				var certificateCache = new Dictionary<string, Certificate>();
				var productNames = new Dictionary<string, string>();
				var seenThumbprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				int added = 0;
				int failed = 0;
				string firstError = null;

				foreach (var order in orders)
				{
					cancelToken.ThrowIfCancellationRequested();
					try
					{
						string action = order.Attributes?.Action;
						string orderStatus = order.Attributes?.Status;
						if (string.Equals(action, "revoke", StringComparison.OrdinalIgnoreCase))
						{
							_logger.LogDebug($"Order {order.Id} is a revoke order. Skipping...");
							continue;
						}
						if (string.Equals(orderStatus, "rejected", StringComparison.OrdinalIgnoreCase)
							|| string.Equals(orderStatus, "checked_out", StringComparison.OrdinalIgnoreCase))
						{
							_logger.LogInformation($"Order {order.Id} has status {orderStatus} and has not issued a certificate. Skipping...");
							continue;
						}

						string certId = order.Relationships?.Certificate?.Data?.id;
						if (string.IsNullOrEmpty(certId))
						{
							_logger.LogInformation($"Order {order.Id} does not reference a certificate. Skipping...");
							continue;
						}

						if (changedSince.HasValue
							&& !revokedSinceCertIds.Contains(certId)
							&& !IsOrderChangedSince(order, changedSince.Value))
						{
							unchanged++;
							continue;
						}

						if (!certificateCache.TryGetValue(certId, out Certificate certInfo))
						{
							certInfo = Task.Run(async () => await client.GetCertificate(certId)).Result.Certificate;
							certificateCache[certId] = certInfo;
						}
						if (certInfo?.Attributes == null)
						{
							throw new Exception($"Certificate {certId} for order {order.Id} returned no details.");
						}
						if (!TryConvertToKeyfactorStatus(certInfo.Attributes.Status, out int status))
						{
							// A status this plugin does not know is not an error worth failing the whole sync for;
							// skip the certificate and say so, so the status can be added if it should be synchronized.
							_logger.LogWarning($"Certificate {certId} (order {order.Id}) has unrecognized status '{certInfo.Attributes.Status}'. Skipping...");
							continue;
						}
						if (status == (int)EndEntityStatus.EXTERNALVALIDATION)
						{
							// The certificate has an order still waiting for issuance. Orders that were already delivered
							// (e.g. the certificate being reissued) still hold valid PEMs and must not be hidden.
							if (!string.Equals(orderStatus, "delivered", StringComparison.OrdinalIgnoreCase))
							{
								_logger.LogInformation($"Certificate {certId} (order {order.Id}) is still waiting for issuance.");
								continue;
							}
							status = (int)EndEntityStatus.GENERATED;
						}

						string pem = Task.Run(async () => await client.GetOrderPem(order.Id)).Result;
						if (string.IsNullOrEmpty(pem))
						{
							_logger.LogInformation($"Order {order.Id} has no PEM data. Skipping...");
							continue;
						}

						var (pemSerial, thumbprint) = ParseCertificateIdentifiers(pem);
						if (!seenThumbprints.Add(thumbprint))
						{
							_logger.LogDebug($"Order {order.Id} returned a certificate already synchronized (thumbprint {thumbprint}). Skipping...");
							continue;
						}

						// The order that issued the certificate's current serial keeps the ID format used by earlier
						// versions (and by GetSingleRecord); earlier orders use the serial from their own PEM.
						bool isCurrent = SerialsMatch(certInfo.Attributes.Serial, pemSerial);
						string serialForId = isCurrent ? certInfo.Attributes.Serial : pemSerial;

						// Cache by the order's product ID so GetCertificateProduct is called once per unique product.
						// If an order does not report its product, fall back to caching per certificate.
						string orderProductId = order.Relationships?.Product?.Data?.id;
						string productKey = string.IsNullOrEmpty(orderProductId) ? $"certificate:{certId}" : $"product:{orderProductId}";
						if (!productNames.TryGetValue(productKey, out string productName))
						{
							var certProduct = Task.Run(async () => await client.GetCertificateProduct(certId)).Result;
							productName = certProduct.CertificateProduct.Attributes.Name;
							productNames[productKey] = productName;
						}

						var newCert = new AnyCAPluginCertificate()
						{
							CARequestID = $"{certId}-{serialForId}",
							OldCARequestID = isCurrent ? certId : null,
							ProductID = productName,
							Status = status,
							Certificate = pem,
							RevocationDate = (status == (int)EndEntityStatus.REVOKED && revocationDates.TryGetValue(certId, out DateTime revokedAt)) ? revokedAt : null
						};

						blockingBuffer.Add(newCert);
						added++;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						// One bad order (e.g. an unknown certificate status) must not abort the whole sync.
						failed++;
						firstError ??= $"order {order.Id}: {ex.Message}";
						_logger.LogError($"Skipping order {order.Id} during synchronization: {ex.Message}");
					}
				}

				_logger.LogInformation($"Synchronization finished: {added} certificate(s) returned, {unchanged} order(s) unchanged since the last sync, {failed} order(s) failed.");
				if (failed > 0)
				{
					// Report the failure instead of finishing "successfully". An incremental sync would otherwise never
					// retry these orders once the last-sync time moves past them.
					throw new Exception($"Synchronization completed with {failed} failed order(s); {added} certificate(s) were returned. First error: {firstError}");
				}
			}
			finally
			{
				blockingBuffer.CompleteAdding();
			}
		}

		// Maps each certificate ID to the creation time (UTC) of its revoke order. If a certificate has several
		// revoke orders the earliest one is used; rejected revoke orders and orders without a usable created_at
		// are ignored, so a certificate with no usable revoke order simply has no entry.
		private static Dictionary<string, DateTime> GetRevocationDates(IEnumerable<Order> orders)
		{
			var revocationDates = new Dictionary<string, DateTime>();
			foreach (var order in orders)
			{
				string certId = order.Relationships?.Certificate?.Data?.id;
				if (string.IsNullOrEmpty(certId)
					|| !string.Equals(order.Attributes?.Action, "revoke", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(order.Attributes?.Status, "rejected", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				if (!DateTimeOffset.TryParse(order.Attributes?.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset created))
				{
					continue;
				}

				DateTime createdUtc = created.UtcDateTime;
				if (!revocationDates.TryGetValue(certId, out DateTime existing) || createdUtc < existing)
				{
					revocationDates[certId] = createdUtc;
				}
			}
			return revocationDates;
		}

		// True if the order was created or updated after the given time. An order with no usable timestamp is
		// treated as changed, so it is synchronized rather than silently skipped.
		private static bool IsOrderChangedSince(Order order, DateTimeOffset since)
		{
			bool foundTimestamp = false;
			foreach (string raw in new[] { order.Attributes?.CreatedAt, order.Attributes?.UpdatedAt })
			{
				if (!string.IsNullOrEmpty(raw)
					&& DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
				{
					foundTimestamp = true;
					if (parsed > since)
					{
						return true;
					}
				}
			}
			return !foundTimestamp;
		}

		private static (string Serial, string Thumbprint) ParseCertificateIdentifiers(string pem)
		{
			using var x509 = X509Certificate2.CreateFromPem(pem);
			return (x509.SerialNumber, x509.Thumbprint);
		}

		private static bool SerialsMatch(string left, string right)
		{
			if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
			{
				return false;
			}
			return string.Equals(left.Trim().TrimStart('0'), right.Trim().TrimStart('0'), StringComparison.OrdinalIgnoreCase);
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
			// Uses the same rules as enrollment, so a template that would fail to enroll fails validation too.
			DetermineDuration(foundProduct, productInfo);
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

		// Chooses the certificate duration for an order from the product's allowed_durations:
		//  - exactly one allowed duration: that duration is used (any Lifetime parameter is not needed);
		//  - several: the Lifetime parameter must be present and match one of them (case-insensitive);
		//  - none listed: nothing to validate against, so the Lifetime parameter is used as given.
		// Otherwise an exception is thrown.
		private static string DetermineDuration(Product product, EnrollmentProductInfo productInfo)
		{
			var allowedDurations = product?.Attributes?.Durations?.Where(d => !string.IsNullOrWhiteSpace(d)).ToList()
				?? new List<string>();

			string lifetime = null;
			if (productInfo.ProductParameters != null
				&& productInfo.ProductParameters.TryGetValue(Constants.Config.Template.LIFETIME, out string lifetimeValue)
				&& !string.IsNullOrWhiteSpace(lifetimeValue))
			{
				lifetime = lifetimeValue.Trim();
			}

			if (allowedDurations.Count == 1)
			{
				return allowedDurations[0];
			}

			if (allowedDurations.Count == 0)
			{
				if (lifetime == null)
				{
					throw new Exception($"Product ID {productInfo.ProductID} lists no allowed durations and no {Constants.Config.Template.LIFETIME} value was provided.");
				}
				return lifetime;
			}

			if (lifetime == null)
			{
				throw new Exception($"Product ID {productInfo.ProductID} allows several durations, so a {Constants.Config.Template.LIFETIME} value is required. Valid values for this product are: {string.Join(", ", allowedDurations)}");
			}

			string matchedDuration = allowedDurations.FirstOrDefault(d => string.Equals(d.Trim(), lifetime, StringComparison.OrdinalIgnoreCase));
			if (matchedDuration == null)
			{
				throw new Exception($"Product ID {productInfo.ProductID} has an invalid {Constants.Config.Template.LIFETIME} value {lifetime}. Valid values for this product are: {string.Join(", ", allowedDurations)}");
			}
			return matchedDuration;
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
			if (!TryConvertToKeyfactorStatus(status, out int keyfactorStatus))
			{
				throw new Exception($"Request ID {certId} has unknown status {status}");
			}
			return keyfactorStatus;
		}

		// Returns false for a certificate status this plugin does not recognize, instead of throwing, so a caller
		// that can safely ignore such a certificate (synchronization) is not forced to fail.
		private static bool TryConvertToKeyfactorStatus(string status, out int keyfactorStatus)
		{
			switch ((status ?? string.Empty).ToUpperInvariant())
			{
				case "ACTIVE":
				case "EXPIRED":
				case "DO_NOT_RENEW":
				case "TRANSFERRED":
					keyfactorStatus = (int)EndEntityStatus.GENERATED;
					return true;

				case "WAITING":
					keyfactorStatus = (int)EndEntityStatus.EXTERNALVALIDATION;
					return true;

				case "REVOKED":
					keyfactorStatus = (int)EndEntityStatus.REVOKED;
					return true;

				default:
					keyfactorStatus = 0;
					return false;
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
