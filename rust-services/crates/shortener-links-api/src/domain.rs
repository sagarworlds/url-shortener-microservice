use rand::Rng;
use url::Url;

pub const MIN_CODE_LENGTH: usize = 3;
pub const MAX_CODE_LENGTH: usize = 32;
pub const GENERATED_CODE_LENGTH: usize = 7;

const ALPHABET: &[u8] = b"0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

/// Validates a short code or custom alias against length and Base62 rules.
pub fn validate_short_code(value: &str) -> Result<String, &'static str> {
    let trimmed = value.trim();
    if trimmed.is_empty() {
        return Err("Short code cannot be empty.");
    }
    if !(MIN_CODE_LENGTH..=MAX_CODE_LENGTH).contains(&value.len()) {
        return Err("Short code must be between 3 and 32 characters.");
    }
    if !value.bytes().all(|b| ALPHABET.contains(&b)) {
        return Err("Short code may only contain letters (A-Z, a-z) and digits (0-9).");
    }
    Ok(value.to_string())
}

/// Generates a random 7-character Base62 short code.
pub fn generate_short_code() -> String {
    let mut rng = rand::thread_rng();
    (0..GENERATED_CODE_LENGTH)
        .map(|_| {
            let idx = rng.gen_range(0..ALPHABET.len());
            ALPHABET[idx] as char
        })
        .collect()
}

/// Validates that the destination URL is an absolute http or https URL.
pub fn validate_destination_url(value: &str) -> Result<String, &'static str> {
    if value.trim().is_empty() {
        return Err("Destination URL cannot be empty.");
    }
    let parsed = Url::parse(value)
        .map_err(|_| "Destination URL must be an absolute http or https URL.")?;
    if parsed.scheme() != "http" && parsed.scheme() != "https" {
        return Err("Destination URL must be an absolute http or https URL.");
    }
    Ok(parsed.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn valid_generated_code_passes_validation() {
        for _ in 0..20 {
            let code = generate_short_code();
            assert_eq!(code.len(), GENERATED_CODE_LENGTH);
            assert!(validate_short_code(&code).is_ok());
        }
    }

    #[test]
    fn rejects_invalid_short_codes() {
        assert!(validate_short_code("").is_err());
        assert!(validate_short_code("ab").is_err());
        assert!(validate_short_code("bad-char").is_err());
        assert!(validate_short_code(&"a".repeat(33)).is_err());
    }

    #[test]
    fn validates_http_and_https_urls_only() {
        assert!(validate_destination_url("https://example.com/path").is_ok());
        assert!(validate_destination_url("http://localhost:4200").is_ok());
        assert!(validate_destination_url("javascript:alert(1)").is_err());
        assert!(validate_destination_url("/relative/path").is_err());
    }
}
