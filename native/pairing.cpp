#include <array>
#include <cstdint>
#include <new>
#include <openssl/mem.h>
#include "crypto/spake2plus/internal.h"

namespace {
using namespace bssl::spake2plus;
constexpr std::uint8_t Guest[] = {'g','u','e','s','t'};
constexpr std::uint8_t Host[] = {'h','o','s','t'};
struct PairState {
    bool is_prover;
    Prover prover;
    Verifier verifier;
};
}

#define LD_EXPORT extern "C" __declspec(dllexport)
LD_EXPORT PairState* ld_pake_create(int is_prover, const std::uint8_t* code,
    const std::uint8_t* context, unsigned context_length) {
    if (!code || !context || context_length > 256) return nullptr;
    for (unsigned i = 0; i < 8; ++i) if (code[i] < '0' || code[i] > '9') return nullptr;
    auto state = new (std::nothrow) PairState{is_prover != 0};
    if (!state) return nullptr;
    std::array<std::uint8_t, kVerifierSize> w0{}, w1{};
    std::array<std::uint8_t, kRegistrationRecordSize> record{};
    auto registered = Register({w0.data(), w0.size()}, {w1.data(), w1.size()},
        {record.data(), record.size()}, {code, 8}, Guest, Host);
    bssl::Span<const std::uint8_t> binding(context, context_length);
    auto ok = registered && (state->is_prover
        ? state->prover.Init(binding, Guest, Host, {w0.data(), w0.size()}, {w1.data(), w1.size()})
        : state->verifier.Init(binding, Guest, Host, {w0.data(), w0.size()}, {record.data(), record.size()}));
    OPENSSL_cleanse(w0.data(), w0.size());
    OPENSSL_cleanse(w1.data(), w1.size());
    OPENSSL_cleanse(record.data(), record.size());
    if (ok) return state;
    delete state;
    return nullptr;
}
LD_EXPORT void ld_pake_free(PairState* state) { delete state; }
LD_EXPORT int ld_pake_share(PairState* state, std::uint8_t* output) {
    return state && state->is_prover && output && state->prover.GenerateShare({output, kShareSize});
}
LD_EXPORT int ld_pake_verifier_share(PairState* state, const std::uint8_t* input, std::uint8_t* output) {
    if (!state || state->is_prover || !input || !output) return 0;
    std::array<std::uint8_t, kSecretSize> secret{};
    auto ok = state->verifier.ProcessProverShare({output, kShareSize}, {output + kShareSize, kConfirmSize},
        {secret.data(), secret.size()}, {input, kShareSize});
    OPENSSL_cleanse(secret.data(), secret.size());
    return ok;
}
LD_EXPORT int ld_pake_prover_confirm(PairState* state, const std::uint8_t* input, std::uint8_t* output) {
    if (!state || !state->is_prover || !input || !output) return 0;
    std::array<std::uint8_t, kSecretSize> secret{};
    auto ok = state->prover.ComputeConfirmation({output, kConfirmSize}, {secret.data(), secret.size()},
        {input, kShareSize}, {input + kShareSize, kConfirmSize});
    OPENSSL_cleanse(secret.data(), secret.size());
    return ok;
}
LD_EXPORT int ld_pake_verifier_confirm(PairState* state, const std::uint8_t* input) {
    return state && !state->is_prover && input && state->verifier.VerifyProverConfirmation({input, kConfirmSize});
}
