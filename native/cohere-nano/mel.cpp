#include <cstddef>
#include <type_traits>
#include <cstdint>
#include <immintrin.h>

using std::size_t;

#include <cmath>

static inline __m256d lane(double x) { return _mm256_set1_pd(x); }
static inline size_t reverse9(size_t n) {
    size_t r = 0;
    for (int k = 0; k < 9; ++k, n >>= 1) r = (r << 1) | (n & 1);
    return r;
}

extern "C" __declspec(dllexport) int mk_mel(
    const float* pcm, size_t count, const double* window, const double* cosine,
    const double* sine, const int* ranges, const float* weights,
    float* output, size_t length, size_t begin, size_t end) {
    if (!pcm || !output || !window || !cosine || !sine || !ranges || !weights ||
        count > 16000 * 35 || length != count / 160 * 128 || begin >= end || end > count / 160)
        return 0;
    for (int m = 0; m < 128; m++) {
        if (ranges[2*m] < 0 || ranges[2*m+1] > 257 || ranges[2*m+1] < ranges[2*m]) return 0;
    }
    alignas(32) __m256d re[512], im[512];
    for (size_t base = begin; base < end; base += 4) {
        const int first = static_cast<int>(base) * 160 - 256;
        auto read = [pcm, count](int k) {
            if (k < 0 || size_t(k) >= count) return 0.0f;
            return k == 0 ? pcm[0] : pcm[k] - 0.97f * pcm[k-1];
        };
        for (int i = 0; i < 512; i++) {
            const size_t j = reverse9(i);
            int k = first + i;
            const auto x = _mm_set_ps(read(k+480), read(k+320), read(k+160), read(k));
            re[j] = _mm256_mul_pd(_mm256_cvtps_pd(x), lane(window[i]));
            im[j] = _mm256_setzero_pd();
        }
        for (int half = 1; half < 512; half *= 2) {
            for (int offset = 0; offset < 512; offset += 2 * half) {
                for (int k = 0; k < half; k++) {
                    int a = offset+k, b = a+half, t = k*(256/half);
                    auto c = lane(cosine[t]), s = lane(sine[t]);
                    auto u = _mm256_sub_pd(_mm256_mul_pd(re[b],c), _mm256_mul_pd(im[b],s));
                    auto v = _mm256_add_pd(_mm256_mul_pd(re[b],s), _mm256_mul_pd(im[b],c));
                    re[b] = _mm256_sub_pd(re[a],u);
                    im[b] = _mm256_sub_pd(im[a],v);
                    re[a] = _mm256_add_pd(re[a],u);
                    im[a] = _mm256_add_pd(im[a],v);
                }
            }
        }
        for (int j=0;j<257;j++)
            re[j]=_mm256_add_pd(_mm256_mul_pd(re[j],re[j]),_mm256_mul_pd(im[j],im[j]));
        for (int m=0;m<128;m++) {
            auto energy = _mm256_setzero_pd();
            for (int k=ranges[2*m];k<ranges[2*m+1];k++)
                energy=_mm256_add_pd(energy,_mm256_mul_pd(re[k],lane(weights[m*257+k])));
            alignas(32) double power[4];
            _mm256_store_pd(power,energy);
            for(size_t f=0;f<4 && base+f<end;f++)
                output[(base+f)*128+m] = static_cast<float>(std::log(power[f]+0x1p-24));
        }
    }
    return 1;
}
