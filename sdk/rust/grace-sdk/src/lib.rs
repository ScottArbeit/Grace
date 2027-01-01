#[allow(dead_code)]
mod generated;
// The generated OpenAPI client stays private to the crate; the facade does not call it yet.
#[allow(dead_code)]
mod openapi;
#[cfg(test)]
mod openapi_branch_wire_tests;
#[cfg(test)]
mod openapi_diff_decode_tests;
#[cfg(test)]
mod openapi_owner_cache_decode_tests;
#[cfg(test)]
mod upload_session_tests;

pub struct GraceClient;

impl GraceClient {
    pub fn api_contract_version(&self) -> &'static str {
        generated::API_CONTRACT_VERSION
    }

    pub fn openapi_projection_sha256(&self) -> &'static str {
        generated::OPENAPI_PROJECTION_SHA256
    }
}

#[cfg(test)]
mod tests {
    use super::GraceClient;

    #[test]
    fn facade_exposes_contract_metadata() {
        let client = GraceClient;

        assert!(!client.api_contract_version().is_empty());
        assert_eq!(client.openapi_projection_sha256().len(), 64);
    }
}
