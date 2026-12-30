# Security

ImageFormatter reads images from sources that nobody checked, so a damaged or hostile image that gets past its limits is a security problem.

## Reporting

Report privately through [Security > Report a vulnerability](https://github.com/AronMarinelli/ImageFormatter/security/advisories/new). Please do not open a public issue.

Include the version, the address or the code that causes the problem and, if you can, the image. These count as vulnerabilities:

- An image that causes a response with status 500, a read outside its data, an endless loop, or more memory than the configured limits allow
- A request that reaches a file outside a configured folder or container
- An address that is accepted without a valid signature where one is required
- A response that ends up in the cache under the address of a different one

## Supported versions

The latest release of the current major version receives corrections.
