1.0.0  
* Initial Release  

1.1.0  
* Added support for renew/reissue  
* Made CARequestID more consistent for pending/external validation certs  
* Allow for the specifying of custom lifetimes for certs, and comparing the provided value to the allowed values  
* ApiToken is now hidden in the UI  
* ApiUrl must now be an https:// URL, so the API token is never sent in cleartext. Existing CAs configured with http:// must be updated  
* The Enabled flag is now enforced for enrollment, revocation, retrieval and synchronization, not just Ping  
* Fixed ValidateCAConnectionInfo not reporting missing configuration values  
* Fixed the renew/reissue decision being skewed by the server time zone. A certificate that cannot be renewed yet is now reissued  
* Orders for new certificates no longer send an empty certificate relationship  
* Product names are now matched case-insensitively during enrollment, consistent with validation  
* API error responses now include the details field, and non-JSON error responses report the HTTP status  
* Missing template parameters now produce clear errors instead of exceptions  
* Synchronization now always completes, honors cancellation, and skips a single bad certificate instead of aborting  
* Organization and product lists are now read across all pages, so accounts with many organizations or products no longer miss entries  
* Looking up a certificate that is still awaiting issuance now returns a pending status instead of an error  
* Synchronization now fails with an error when every certificate it attempted failed, instead of reporting success  
* Reissuing a certificate whose product has accept_reissue set to false now fails with a clear error  