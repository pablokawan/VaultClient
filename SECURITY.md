# Security Policy

VaultClient handles credentials and sensitive configuration. Secure defaults and responsible vulnerability reporting are important to the project.

## Supported versions

Security fixes target the latest stable release. Users of older versions should upgrade to the latest release. Pre-release versions are intended for evaluation and feedback.

## Reporting a vulnerability

Please report suspected vulnerabilities privately using [GitHub private vulnerability reporting](https://github.com/pablokawan/VaultClient/security/advisories/new). Avoid publishing vulnerability details in public issues, discussions or pull requests while a report is being assessed.

Include the affected library version, a description of the issue and its impact, reproduction steps using synthetic data, and any relevant environment details. Remove credentials, secret values and personally identifiable information from reports and attachments.

Project maintainers will review reports, coordinate remediation and communicate disclosure through the private advisory. Please allow time to investigate and publish a fix before public disclosure.

## Scope

Reports are welcome for flaws in the VaultClient library, including authentication and token lifecycle, request origin and transport, KV operations, configuration refresh, resource limits and inadvertent disclosure of credentials or secret values.

Applications are responsible for the security of their own credential providers, access policies and custom transport configuration. Report vulnerabilities specific to HashiCorp Vault or unrelated dependencies to the corresponding maintainers.
