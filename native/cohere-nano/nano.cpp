// Cohere ASR v2 Nano, Q4_K_M. Single-utterance GGML CPU graph for the
// Muesli Windows runtime. See NOTICE.txt for the architecture and GGUF references.
#include <array>
#include <chrono>
#include <cmath>
#include <cstring>
#include <ggml-alloc.h>
#include <ggml-backend.h>
#include <ggml-cpu.h>
#include <ggml.h>
#include <gguf.h>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
using T = ggml_tensor *;
using std::string;
using Clock = std::chrono::steady_clock;
constexpr int maxTokens = 432, maxFrames = 438, labels = 14965;
constexpr float epsilon = 2.44140625e-10f;
template <class V, void (*F)(V *)> struct Free {
    void operator()(V *p) const { F(p); }
};
template <class V, void (*F)(V *)> using Owner = std::unique_ptr<V, Free<V, F>>;
using Context = Owner<ggml_context, ggml_free>;
void check(bool ok) {
    if (!ok)
        throw std::runtime_error("Nano graph");
}

// Geometry is fixed by the file digest verified by the managed loader.
// All matrices stay in the original GGUF mapping, including the tied embedding.
struct Model {
    Context tensors;
    Owner<gguf_context, gguf_free> meta;
    Owner<ggml_backend, ggml_backend_free> cpu{ggml_backend_cpu_init()};
    Owner<ggml_gallocr, ggml_gallocr_free> encode{ggml_gallocr_new(ggml_backend_cpu_buffer_type())};
    Owner<ggml_gallocr, ggml_gallocr_free> decode{ggml_gallocr_new(ggml_backend_cpu_buffer_type())};
    Context state{ggml_init({size_t(24) << 20, nullptr, false})};
    std::array<T, 24> gain, offset;
    struct Cache {
        T key, value, audioKey, audioValue;
    };
    std::array<Cache, 4> layers;
    std::vector<uint8_t> scratch = std::vector<uint8_t>(8 << 20);
    T weight(const string &name) const {
        auto t = ggml_get_tensor(tensors.get(), name.c_str());
        check(t != nullptr);
        return t;
    }
    Model(uint8_t *bytes, size_t len, int workers) {
        check(len == 334728224 && workers >= 1 && workers <= 16 && cpu && state && encode && decode);
        ggml_context *index = nullptr;
        meta.reset(gguf_init_from_buffer(bytes, len, {true, &index}));
        tensors.reset(index);
        check(meta && tensors && gguf_get_n_tensors(meta.get()) == 915);
        auto m = meta.get();
        for (int i = 0; i < gguf_get_n_tensors(m); i++) {
            auto t = weight(gguf_get_tensor_name(m, i));
            size_t start = gguf_get_data_offset(m) + gguf_get_tensor_offset(m, i);
            check(start < len && ggml_nbytes(t) <= len - start);
            t->data = bytes + start;
        }
        ggml_backend_cpu_set_n_threads(cpu.get(), workers);
        for (int i = 0; i < 24; i++) {
            auto p = "enc.blocks." + std::to_string(i) + ".conv.";
            auto vec = [&](string name) { return static_cast<float *>(weight(p + name)->data); };
            auto a = vec("bn.weight"), b = vec("bn.bias"), v = vec("bn.running_var"),
                 u = vec("bn.running_mean"), bias = vec("depthwise.bias");
            gain[i] = ggml_new_tensor_1d(state.get(), GGML_TYPE_F32, 768);
            offset[i] = ggml_dup_tensor(state.get(), gain[i]);
            for (int j = 0; j < 768; j++) {
                float k = a[j] / std::sqrt(v[j] + 1.e-5f);
                ggml_get_data_f32(gain[i])[j] = k;
                ggml_get_data_f32(offset[i])[j] = b[j] + k * (bias[j] - u[j]);
            }
        }
        auto cache = [&](int heads, int count) {
            return ggml_new_tensor_3d(state.get(), GGML_TYPE_F32, 128, heads, count);
        };
        for (auto &l : layers)
            l = {cache(4, maxTokens), cache(4, maxTokens), cache(8, maxFrames), cache(8, maxFrames)};
    }
};

struct Graph {
    Model &model;
    Context ctx;
    ggml_context *c;
    ggml_cgraph *g;
    T positions, mask = nullptr;
    int n;
    Graph(Model &m, int count, bool encoder)
        : model(m), ctx(ggml_init({m.scratch.size(), m.scratch.data(), true})), c(ctx.get()), n(count) {
        check(c != nullptr);
        g = ggml_new_graph_custom(c, encoder ? 8192 : 1024, false);
        positions = ggml_new_tensor_1d(c, GGML_TYPE_I32, n);
        ggml_set_input(positions);
    }
    void allocate(ggml_gallocr_t plan, int past) {
        check(ggml_gallocr_alloc_graph(plan, g));
        if (mask)
            for (int i = 0; i < n * n; i++)
                static_cast<float *>(mask->data)[i] = (i % n > i / n) ? -INFINITY : 0.0f;
        auto p = static_cast<int32_t *>(positions->data);
        for (int i = 0; i < n; i++)
            p[i] = past + i;
    }
    void run() { check(ggml_backend_graph_compute(model.cpu.get(), g) == GGML_STATUS_SUCCESS); }
    void output(T t) {
        ggml_set_output(t);
        ggml_build_forward_expand(g, t);
    }
    T w(const string &name) { return model.weight(name + ".weight"); }
    T mat(T a, T b) { return ggml_mul_mat(c, a, b); }
    T add(T a, T b) { return ggml_add(c, a, b); }
    T project(T x, const string &p, bool bias = false) {
        auto y = mat(w(p), x);
        return bias ? add(y, model.weight(p + ".bias")) : y;
    }
    T norm(T x, const string &p) { return ggml_mul(c, ggml_rms_norm(c, x, epsilon), w(p)); }
    T heads(T x, int d) { return ggml_reshape_3d(c, x, d, x->ne[0] / d, x->ne[1]); }
    T rotate(T x) { return ggml_rope(c, x, positions, x->ne[0], GGML_ROPE_TYPE_NEOX); }
    T swap(T x) { return ggml_permute(c, x, 0, 2, 1, 3); }
    T attend(T q, T k, T v, bool causal = false) {
        auto s = mat(swap(k), swap(q));
        if (causal && !mask) {
            mask = ggml_new_tensor_2d(c, GGML_TYPE_F32, n, n);
            ggml_set_input(mask);
        }
        auto prob = ggml_soft_max_ext(c, s, causal ? mask : nullptr, 1.f / std::sqrt(float(q->ne[0])), 0);
        auto vt = ggml_cont(c, ggml_permute(c, v, 1, 2, 0, 3));
        auto out = mat(vt, prob);
        return ggml_reshape_2d(c, ggml_cont(c, swap(out)), 8 * q->ne[0], n);
    }
    T feed(T x, string p, string name, bool encoder) {
        auto z = norm(x, p + "norm_" + name);
        auto f = p + (encoder ? name : "ffn") + ".";
        auto h =
            ggml_swiglu_split(c, project(z, f + "gate_proj", encoder), project(z, f + "up_proj", encoder));
        auto y = project(h, f + "down_proj", encoder);
        return add(x, encoder ? ggml_scale(c, y, 0.5f) : y);
    }

    // Stride-2 time/frequency convolution, then two separable stages.
    T compress(T input) {
        T x = input;
        for (int i : {0, 2, 3, 5, 6}) {
            auto p = "enc.pre_encode.conv." + std::to_string(i);
            auto kernel = w(p);
            if (i == 2 || i == 5)
                x = ggml_conv_2d_dw_direct(c, kernel, x, 2, 2, 1, 1, 1, 1);
            else {
                int stride = i == 0 ? 2 : 1, pad = stride - 1;
                auto patches = ggml_im2col(c, kernel, x, stride, stride, pad, pad, 1, 1, true, GGML_TYPE_F32);
                auto size = patches->ne[1] * patches->ne[2];
                auto vals = mat(ggml_reshape_2d(c, patches, patches->ne[0], size),
                                ggml_reshape_2d(c, kernel, patches->ne[0], 256));
                x = ggml_reshape_4d(c, vals, patches->ne[1], patches->ne[2], 256, 1);
            }
            auto bias = ggml_reshape_3d(c, model.weight(p + ".bias"), 1, 1, 256);
            x = add(x, bias);
            if (i != 2 && i != 5)
                x = ggml_silu_inplace(c, x);
        }
        return project(ggml_reshape_2d(c, ggml_cont(c, swap(x)), 4096, n), "enc.pre_encode.out", true);
    }
    T block(T x, int i) {
        auto p = "enc.blocks." + std::to_string(i) + ".";
        x = feed(x, p, "ff1", true);
        auto a = p + "attn.";
        auto h = norm(x, p + "norm_attn");
        auto view = [&](string s) { return heads(project(h, a + "linear_" + s), 96); };
        auto q = rotate(norm(view("q"), a + "q_norm"));
        auto k = rotate(norm(view("k"), a + "k_norm"));
        x = add(x, project(attend(q, k, view("v")), a + "linear_out", true));
        auto b = p + "conv.";
        auto pair = project(norm(x, p + "norm_conv"), b + "pointwise1", true);
        auto half = [&](int j) {
            return ggml_view_2d(c, pair, 768, n, pair->nb[1], j * 768 * sizeof(float));
        };
        auto glu = ggml_mul(c, half(0), ggml_sigmoid(c, half(1)));
        auto time = ggml_cont(c, ggml_transpose(c, glu));
        auto pad = ggml_pad_ext(c, time, 4, 4, 0, 0, 0, 0, 0, 0);
        auto conv = ggml_ssm_conv(c, ggml_reshape_3d(c, pad, n + 8, 768, 1),
                                  ggml_reshape_2d(c, w(b + "depthwise"), 9, 768));
        auto normalized = add(ggml_mul(c, ggml_reshape_2d(c, conv, 768, n), model.gain[i]), model.offset[i]);
        x = add(x, project(ggml_silu(c, normalized), b + "pointwise2", true));
        return feed(x, p, "ff2", true);
    }
    T slice(T cache, int start, int len) {
        return ggml_view_3d(c, cache, cache->ne[0], cache->ne[1], len, cache->nb[1], cache->nb[2],
                            cache->nb[2] * start);
    }
    void store(T src, T dst, int start = 0) {
        auto copy = ggml_cpy(c, src, slice(dst, start, src->ne[2]));
        ggml_build_forward_expand(g, copy);
    }
    void encode(const float *features, int frames, float *timing) {
        auto mel = ggml_new_tensor_4d(c, GGML_TYPE_F32, 128, frames, 1, 1);
        ggml_set_input(mel);
        T x = compress(mel), ctc = nullptr;
        for (int i = 0; i < 24; i++) {
            x = block(x, i);
            if (i == 8 && timing) {
                ctc = project(x, "ts.ctc", true);
                output(ctc);
            }
        }
        auto memory = project(norm(x, "enc.final_norm"), "enc_dec_proj");
        for (int i = 0; i < 4; i++) {
            auto name = "dec.blocks." + std::to_string(i) + ".cross_attn.";
            auto &layer = model.layers[i];
            store(norm(heads(project(memory, name + "k"), 128), name + "k_norm"), layer.audioKey);
            store(heads(project(memory, name + "v"), 128), layer.audioValue);
        }
        allocate(model.encode.get(), 0);
        std::memcpy(mel->data, features, ggml_nbytes(mel));
        run();
        if (ctc)
            std::memcpy(timing, ctc->data, ggml_nbytes(ctc));
    }

    int predict(const int *ids, int past, int length) {
        auto tok = ggml_new_tensor_1d(c, GGML_TYPE_I32, n);
        ggml_set_input(tok);
        auto embed = w("dec.embed.token");
        auto x = ggml_get_rows(c, embed, tok);
        for (int i = 0; i < 4; i++) {
            auto &layer = model.layers[i];
            string p = "dec.blocks." + std::to_string(i) + ".";
            string a = p + "self_attn.";
            auto h = norm(x, p + "norm_self");
            auto q = rotate(norm(heads(project(h, a + "q"), 128), a + "q_norm"));
            auto k = rotate(norm(heads(project(h, a + "k"), 128), a + "k_norm"));
            auto v = heads(project(h, a + "v"), 128);
            store(k, layer.key, past);
            store(v, layer.value, past);
            auto self = attend(q, slice(layer.key, 0, past + n), slice(layer.value, 0, past + n), n > 1);
            x = add(x, project(self, a + "out"));
            a = p + "cross_attn.";
            auto query = norm(heads(project(norm(x, p + "norm_cross"), a + "q"), 128), a + "q_norm");
            auto cross = attend(query, slice(layer.audioKey, 0, length), slice(layer.audioValue, 0, length));
            x = add(x, project(cross, a + "out"));
            x = feed(x, p, "ff", false);
        }
        auto last = ggml_view_2d(c, x, 1024, 1, x->nb[1], (n - 1) * x->nb[1]);
        auto next = ggml_argmax(c, mat(embed, norm(last, "dec.final_norm")));
        output(next);
        allocate(model.decode.get(), past);
        std::memcpy(tok->data, ids, ggml_nbytes(tok));
        run();
        return *static_cast<int32_t *>(next->data);
    }
};
} // namespace
#define API extern "C" __declspec(dllexport)
API Model *nano_open(uint8_t *data, size_t len, int workers) noexcept {
    try {
        return data ? new Model(data, len, workers) : nullptr;
    } catch (...) {
        return nullptr;
    }
}
API void nano_close(Model *m) noexcept { delete m; }
API const char *nano_piece(Model *m, int table, int idx) noexcept {
    if (!m || table < 0 || table > 2 || idx < 0)
        return nullptr;
    const char *names[] = {"tokenizer.ggml.tokens", "stt.cohere_v2.ctc.vocab", "tokenizer.ggml.merges"};
    auto key = gguf_find_key(m->meta.get(), names[table]);
    if (key < 0 || size_t(idx) >= gguf_get_arr_n(m->meta.get(), key))
        return nullptr;
    return gguf_get_arr_str(m->meta.get(), key, idx);
}
API int nano_run(Model *m, const float *mel, int t, int lang, int *ids, int cap, float *scores,
                 int scoreCount, double *ms) noexcept {
    if (!m || !mel || t < 10 || t > 3500 || lang < 0 || lang >= 16384 || !ids || !ms || cap < 1 || cap > 420)
        return -1;
    int steps = (t + 7) / 8;
    if (scores && scoreCount != labels * steps)
        return -1;
    try {
        auto start = Clock::now();
        Graph(*m, steps, true).encode(mel, t, scores);
        *ms = std::chrono::duration<double, std::milli>(Clock::now() - start).count();
        int prompt[] = {13764, 7, 4, 5, 221, lang};
        for (int j = 0; j < cap; j++) {
            int token = Graph(*m, j == 0 ? 6 : 1, false)
                            .predict(j == 0 ? prompt : ids + j - 1, j == 0 ? 0 : j + 5, steps);
            if (token == 3)
                return j;
            if (token < 0 || token >= 16384)
                return -2;
            ids[j] = token;
        }
        return cap;
    } catch (...) {
        return -3;
    }
}
