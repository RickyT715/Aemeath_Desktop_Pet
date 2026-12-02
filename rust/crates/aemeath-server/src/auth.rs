use axum::http::HeaderMap;
use subtle::ConstantTimeEq;

/// Constant-time `Authorization: Bearer <token>` comparison (bypassed only when `expected` is empty).
pub fn verify_bearer_auth(headers: &HeaderMap, expected_token: &str) -> bool {
    if expected_token.is_empty() {
        return true;
    }
    let Some(raw) = headers
        .get(axum::http::header::AUTHORIZATION)
        .and_then(|v| v.to_str().ok())
    else {
        return false;
    };
    let Some(provided) = raw.strip_prefix("Bearer ") else {
        return false;
    };
    if provided.len() != expected_token.len() {
        return false;
    }
    bool::from(provided.as_bytes().ct_eq(expected_token.as_bytes()))
}
