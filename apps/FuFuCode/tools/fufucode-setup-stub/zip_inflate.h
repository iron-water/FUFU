/* Minimal, self-contained RFC 1951 DEFLATE inflater + ZIP central-directory extractor
 * for FuFuCode native SFX installer stub (zero external dependencies).
 * Supports STORE (method 0) and DEFLATE (method 8), ZIP64 sizes/offsets, CRC-32 checks,
 * path-traversal rejection, and prefix-filtered extraction (e.g. "cli/dotnet/").
 * Compiles cleanly under both MSVC (/W3 /WX) and MinGW (gcc -O2 -Wall -Wextra).
 */
#ifndef FUFUCODE_ZIP_INFLATE_H
#define FUFUCODE_ZIP_INFLATE_H

#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

static uint16_t ff_rd16(const uint8_t *p) {
    return (uint16_t)p[0] | ((uint16_t)p[1] << 8);
}

static uint32_t ff_rd32(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint64_t ff_rd64(const uint8_t *p) {
    return (uint64_t)ff_rd32(p) | ((uint64_t)ff_rd32(p + 4) << 32);
}

static uint32_t ff_crc32_update(uint32_t crc, const uint8_t *data, size_t len) {
    crc = ~crc;
    for (size_t i = 0; i < len; i++) {
        crc ^= data[i];
        for (int b = 0; b < 8; b++)
            crc = (crc & 1u) ? ((crc >> 1) ^ 0xEDB88320u) : (crc >> 1);
    }
    return ~crc;
}

/* ==================== RFC 1951 DEFLATE Inflater ==================== */

typedef struct {
    uint16_t count[16];
    uint16_t symbol[288];
} ff_huff_t;

typedef struct {
    const uint8_t *src;
    size_t src_len;
    size_t src_pos;
    uint32_t bit_buf;
    int bit_cnt;
} ff_bitreader_t;

static int ff_fill_bits(ff_bitreader_t *br, int n) {
    while (br->bit_cnt < n) {
        if (br->src_pos >= br->src_len) return 0;
        br->bit_buf |= ((uint32_t)br->src[br->src_pos++]) << br->bit_cnt;
        br->bit_cnt += 8;
    }
    return 1;
}

static int ff_read_bits(ff_bitreader_t *br, int n, uint32_t *out) {
    if (n == 0) { *out = 0; return 1; }
    if (!ff_fill_bits(br, n)) return 0;
    *out = br->bit_buf & ((1u << n) - 1u);
    br->bit_buf >>= n;
    br->bit_cnt -= n;
    return 1;
}

static int ff_huff_build(ff_huff_t *h, const uint8_t *lengths, int num_syms) {
    uint16_t offs[16];
    memset(h->count, 0, sizeof(h->count));
    for (int i = 0; i < num_syms; i++) {
        if (lengths[i] > 15) return 0;
        h->count[lengths[i]]++;
    }
    h->count[0] = 0;
    uint16_t sum = 0;
    for (int bits = 1; bits <= 15; bits++) {
        offs[bits] = sum;
        sum = (uint16_t)(sum + h->count[bits]);
    }
    for (int i = 0; i < num_syms; i++) {
        uint8_t len = lengths[i];
        if (len != 0) h->symbol[offs[len]++] = (uint16_t)i;
    }
    return 1;
}

static int ff_huff_decode(ff_bitreader_t *br, const ff_huff_t *h, int *sym_out) {
    int code = 0, first = 0, index = 0;
    for (int len = 1; len <= 15; len++) {
        uint32_t bit = 0;
        if (!ff_read_bits(br, 1, &bit)) return 0;
        code = (code << 1) | (int)bit;
        int cnt = h->count[len];
        if (code - cnt < first) {
            *sym_out = h->symbol[index + (code - first)];
            return 1;
        }
        index += cnt;
        first = (first + cnt) << 1;
    }
    return 0;
}

static int ff_inflate_block_huff(ff_bitreader_t *br, const ff_huff_t *litlen, const ff_huff_t *dist,
                                 uint8_t *dst, size_t dst_cap, size_t *dst_pos) {
    static const uint16_t len_base[29] = {
        3,4,5,6,7,8,9,10,11,13,15,17,19,23,27,31,35,43,51,59,67,83,99,115,131,163,195,227,258
    };
    static const uint8_t len_extra[29] = {
        0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0
    };
    static const uint16_t dist_base[30] = {
        1,2,3,4,5,7,9,13,17,25,33,49,65,97,129,193,257,385,513,769,
        1025,1537,2049,3073,4097,6145,8193,12289,16385,24577
    };
    static const uint8_t dist_extra[30] = {
        0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13
    };

    for (;;) {
        int sym = 0;
        if (!ff_huff_decode(br, litlen, &sym)) return 0;
        if (sym < 256) {
            if (*dst_pos >= dst_cap) return 0;
            dst[(*dst_pos)++] = (uint8_t)sym;
        } else if (sym == 256) {
            return 1;
        } else {
            int lidx = sym - 257;
            if (lidx < 0 || lidx >= 29) return 0;
            uint32_t extra = 0;
            if (!ff_read_bits(br, len_extra[lidx], &extra)) return 0;
            size_t match_len = (size_t)len_base[lidx] + (size_t)extra;

            int dsym = 0;
            if (!ff_huff_decode(br, dist, &dsym) || dsym < 0 || dsym >= 30) return 0;
            uint32_t dextra = 0;
            if (!ff_read_bits(br, dist_extra[dsym], &dextra)) return 0;
            size_t match_dist = (size_t)dist_base[dsym] + (size_t)dextra;
            if (match_dist == 0 || match_dist > *dst_pos || *dst_pos + match_len > dst_cap) return 0;

            for (size_t i = 0; i < match_len; i++) {
                dst[*dst_pos] = dst[*dst_pos - match_dist];
                (*dst_pos)++;
            }
        }
    }
}

static int ff_inflate_buffer(const uint8_t *src, size_t src_len, uint8_t *dst, size_t dst_cap, size_t *out_len) {
    ff_bitreader_t br;
    br.src = src;
    br.src_len = src_len;
    br.src_pos = 0;
    br.bit_buf = 0;
    br.bit_cnt = 0;

    size_t dst_pos = 0;
    uint32_t bfinal = 0;
    do {
        uint32_t btype = 0;
        if (!ff_read_bits(&br, 1, &bfinal)) return 0;
        if (!ff_read_bits(&br, 2, &btype)) return 0;

        if (btype == 0) {
            /* Stored (uncompressed) block */
            int discard = br.bit_cnt & 7;
            uint32_t dummy = 0;
            if (discard > 0 && !ff_read_bits(&br, discard, &dummy)) return 0;
            /* Drain any buffered full bytes back to src_pos */
            while (br.bit_cnt >= 8) { br.src_pos--; br.bit_cnt -= 8; }
            br.bit_buf = 0;
            br.bit_cnt = 0;
            if (br.src_pos + 4 > br.src_len) return 0;
            uint16_t len = ff_rd16(br.src + br.src_pos);
            uint16_t nlen = ff_rd16(br.src + br.src_pos + 2);
            br.src_pos += 4;
            if ((uint16_t)~len != nlen) return 0;
            if (br.src_pos + len > br.src_len || dst_pos + len > dst_cap) return 0;
            memcpy(dst + dst_pos, br.src + br.src_pos, len);
            br.src_pos += len;
            dst_pos += len;
        } else if (btype == 1) {
            /* Fixed Huffman */
            uint8_t ll[288], dl[32];
            int i;
            for (i = 0; i <= 143; i++) ll[i] = 8;
            for (; i <= 255; i++) ll[i] = 9;
            for (; i <= 279; i++) ll[i] = 7;
            for (; i <= 287; i++) ll[i] = 8;
            for (i = 0; i < 32; i++) dl[i] = 5;
            ff_huff_t lit, dst_h;
            if (!ff_huff_build(&lit, ll, 288) || !ff_huff_build(&dst_h, dl, 32)) return 0;
            if (!ff_inflate_block_huff(&br, &lit, &dst_h, dst, dst_cap, &dst_pos)) return 0;
        } else if (btype == 2) {
            /* Dynamic Huffman */
            static const uint8_t cl_order[19] = {
                16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15
            };
            uint32_t hlit_r = 0, hdist_r = 0, hclen_r = 0;
            if (!ff_read_bits(&br, 5, &hlit_r) || !ff_read_bits(&br, 5, &hdist_r) || !ff_read_bits(&br, 4, &hclen_r))
                return 0;
            int hlit = (int)hlit_r + 257;
            int hdist = (int)hdist_r + 1;
            int hclen = (int)hclen_r + 4;
            if (hlit > 286 || hdist > 30) return 0;

            uint8_t cl_lens[19];
            memset(cl_lens, 0, sizeof(cl_lens));
            for (int i = 0; i < hclen; i++) {
                uint32_t v = 0;
                if (!ff_read_bits(&br, 3, &v)) return 0;
                cl_lens[cl_order[i]] = (uint8_t)v;
            }
            ff_huff_t cl_huff;
            if (!ff_huff_build(&cl_huff, cl_lens, 19)) return 0;

            uint8_t lengths[286 + 32];
            int total = hlit + hdist;
            int idx = 0;
            while (idx < total) {
                int sym = 0;
                if (!ff_huff_decode(&br, &cl_huff, &sym)) return 0;
                if (sym < 16) {
                    lengths[idx++] = (uint8_t)sym;
                } else {
                    uint32_t rep = 0;
                    uint8_t val = 0;
                    if (sym == 16) {
                        if (idx == 0 || !ff_read_bits(&br, 2, &rep)) return 0;
                        rep += 3;
                        val = lengths[idx - 1];
                    } else if (sym == 17) {
                        if (!ff_read_bits(&br, 3, &rep)) return 0;
                        rep += 3;
                    } else if (sym == 18) {
                        if (!ff_read_bits(&br, 7, &rep)) return 0;
                        rep += 11;
                    } else {
                        return 0;
                    }
                    if (idx + (int)rep > total) return 0;
                    while (rep--) lengths[idx++] = val;
                }
            }
            ff_huff_t lit, dst_h;
            if (!ff_huff_build(&lit, lengths, hlit) || !ff_huff_build(&dst_h, lengths + hlit, hdist)) return 0;
            if (!ff_inflate_block_huff(&br, &lit, &dst_h, dst, dst_cap, &dst_pos)) return 0;
        } else {
            return 0;
        }
    } while (!bfinal);

    *out_len = dst_pos;
    return 1;
}

/* ==================== Win32 File/Directory Helpers ==================== */

static int ff_read_at(HANDLE hFile, uint64_t offset, void *buf, uint32_t len) {
    LARGE_INTEGER li;
    li.QuadPart = (LONGLONG)offset;
    if (!SetFilePointerEx(hFile, li, NULL, FILE_BEGIN)) return 0;
    uint8_t *dst = (uint8_t *)buf;
    uint32_t rem = len;
    while (rem > 0) {
        DWORD got = 0;
        if (!ReadFile(hFile, dst, rem, &got, NULL) || got == 0) return 0;
        dst += got;
        rem -= got;
    }
    return 1;
}

static int ff_write_all(HANDLE hFile, const uint8_t *buf, size_t len) {
    size_t pos = 0;
    while (pos < len) {
        DWORD chunk = (len - pos) > 0x1000000u ? 0x1000000u : (DWORD)(len - pos);
        DWORD written = 0;
        if (!WriteFile(hFile, buf + pos, chunk, &written, NULL) || written == 0) return 0;
        pos += written;
    }
    return 1;
}

static void ff_ensure_parent_dirs_w(const wchar_t *fullPath) {
    wchar_t tmp[4096];
    size_t n = wcslen(fullPath);
    if (n >= 4096) return;
    wcscpy(tmp, fullPath);
    for (wchar_t *p = tmp + 3; *p; p++) {
        if (*p == L'\\' || *p == L'/') {
            wchar_t saved = *p;
            *p = L'\0';
            CreateDirectoryW(tmp, NULL);
            *p = saved;
        }
    }
}

static int ff_is_safe_rel_path(const char *rel, size_t len) {
    if (len == 0) return 0;
    if (rel[0] == '/' || rel[0] == '\\') return 0;
    for (size_t i = 0; i < len; i++) {
        char c = rel[i];
        if (c == ':' || c == '\0') return 0;
        if (c == '.' && i + 1 < len && rel[i + 1] == '.') {
            int start_ok = (i == 0 || rel[i - 1] == '/' || rel[i - 1] == '\\');
            int end_ok = (i + 2 == len || rel[i + 2] == '/' || rel[i + 2] == '\\');
            if (start_ok && end_ok) return 0;
        }
    }
    return 1;
}

static int ff_ci_starts_with(const char *str, size_t strLen, const char *prefix, size_t prefixLen) {
    if (strLen < prefixLen) return 0;
    for (size_t i = 0; i < prefixLen; i++) {
        char a = str[i];
        char b = prefix[i];
        if (a == '\\') a = '/';
        if (a >= 'A' && a <= 'Z') a = (char)(a - 'A' + 'a');
        if (b >= 'A' && b <= 'Z') b = (char)(b - 'A' + 'a');
        if (a != b) return 0;
    }
    return 1;
}

/* Extracts entries from a ZIP slice [sliceOffset .. sliceOffset + sliceSize) inside hFile.
 * When prefixFilter != NULL (e.g. "cli/dotnet/"), extracts only matching entries with prefix stripped.
 * Returns number of extracted files on success, or -1 on error.
 */
static int ff_extract_zip_slice(HANDLE hFile,
                                uint64_t sliceOffset,
                                uint64_t sliceSize,
                                const wchar_t *destRootW,
                                const char *prefixFilter) {
    if (sliceSize < 22) return -1;

    uint32_t tailLen = sliceSize > 65557u ? 65557u : (uint32_t)sliceSize;
    uint8_t *tail = (uint8_t *)malloc(tailLen);
    if (!tail) return -1;
    if (!ff_read_at(hFile, sliceOffset + sliceSize - tailLen, tail, tailLen)) {
        free(tail);
        return -1;
    }

    int eocdIdx = -1;
    for (int i = (int)tailLen - 22; i >= 0; i--) {
        if (ff_rd32(tail + i) == 0x06054b50u) {
            uint16_t commentLen = ff_rd16(tail + i + 20);
            if ((uint32_t)(i + 22 + commentLen) == tailLen) {
                eocdIdx = i;
                break;
            }
        }
    }
    if (eocdIdx < 0) { free(tail); return -1; }

    uint64_t entryCount = ff_rd16(tail + eocdIdx + 10);
    uint64_t cdSize = ff_rd32(tail + eocdIdx + 12);
    uint64_t cdOffset = ff_rd32(tail + eocdIdx + 16);

    /* Handle ZIP64 EOCD if standard fields are saturated. */
    if ((entryCount == 0xFFFFu || cdSize == 0xFFFFFFFFu || cdOffset == 0xFFFFFFFFu) && eocdIdx >= 20) {
        if (ff_rd32(tail + eocdIdx - 20) == 0x07064b50u) {
            uint64_t z64Off = ff_rd64(tail + eocdIdx - 12);
            uint8_t z64[56];
            if (z64Off + 56 <= sliceSize && ff_read_at(hFile, sliceOffset + z64Off, z64, 56) &&
                ff_rd32(z64) == 0x06064b50u) {
                entryCount = ff_rd64(z64 + 32);
                cdSize = ff_rd64(z64 + 40);
                cdOffset = ff_rd64(z64 + 48);
            }
        }
    }
    free(tail);

    if (cdOffset + cdSize > sliceSize || cdSize > 64u * 1024u * 1024u) return -1;
    uint8_t *cd = (uint8_t *)malloc((size_t)cdSize);
    if (!cd) return -1;
    if (!ff_read_at(hFile, sliceOffset + cdOffset, cd, (uint32_t)cdSize)) {
        free(cd);
        return -1;
    }

    CreateDirectoryW(destRootW, NULL);
    size_t prefixLen = prefixFilter ? strlen(prefixFilter) : 0;
    size_t pos = 0;
    int extracted = 0;

    for (uint64_t e = 0; e < entryCount; e++) {
        if (pos + 46 > cdSize) { free(cd); return -1; }
        const uint8_t *rec = cd + pos;
        if (ff_rd32(rec) != 0x02014b50u) { free(cd); return -1; }

        uint16_t method = ff_rd16(rec + 10);
        uint32_t expectedCrc = ff_rd32(rec + 16);
        uint64_t compSize = ff_rd32(rec + 20);
        uint64_t uncompSize = ff_rd32(rec + 24);
        uint16_t nameLen = ff_rd16(rec + 28);
        uint16_t extraLen = ff_rd16(rec + 30);
        uint16_t commentLen = ff_rd16(rec + 32);
        uint64_t localOff = ff_rd32(rec + 42);

        if (pos + 46 + nameLen + extraLen + commentLen > cdSize) { free(cd); return -1; }

        /* Parse optional ZIP64 extra field (tag 0x0001). */
        if (compSize == 0xFFFFFFFFu || uncompSize == 0xFFFFFFFFu || localOff == 0xFFFFFFFFu) {
            const uint8_t *ex = rec + 46 + nameLen;
            size_t exPos = 0;
            while (exPos + 4 <= extraLen) {
                uint16_t tag = ff_rd16(ex + exPos);
                uint16_t sz = ff_rd16(ex + exPos + 2);
                exPos += 4;
                if (exPos + sz > extraLen) break;
                if (tag == 0x0001u) {
                    size_t f = 0;
                    if (uncompSize == 0xFFFFFFFFu && f + 8 <= sz) { uncompSize = ff_rd64(ex + exPos + f); f += 8; }
                    if (compSize == 0xFFFFFFFFu && f + 8 <= sz) { compSize = ff_rd64(ex + exPos + f); f += 8; }
                    if (localOff == 0xFFFFFFFFu && f + 8 <= sz) { localOff = ff_rd64(ex + exPos + f); f += 8; }
                    break;
                }
                exPos += sz;
            }
        }

        const char *name = (const char *)(rec + 46);
        pos += (size_t)46 + nameLen + extraLen + commentLen;

        /* Skip directories */
        if (nameLen == 0 || name[nameLen - 1] == '/' || name[nameLen - 1] == '\\') continue;
        if (!ff_is_safe_rel_path(name, nameLen)) { free(cd); return -1; }

        const char *relName = name;
        size_t relLen = nameLen;
        if (prefixFilter) {
            if (!ff_ci_starts_with(name, nameLen, prefixFilter, prefixLen)) continue;
            relName = name + prefixLen;
            relLen = nameLen - prefixLen;
            if (relLen == 0) continue;
        }

        if (method != 0 && method != 8) { free(cd); return -1; }
        if (uncompSize > 256u * 1024u * 1024u || compSize > 256u * 1024u * 1024u) { free(cd); return -1; }

        uint8_t lfh[30];
        if (localOff + 30 > sliceSize || !ff_read_at(hFile, sliceOffset + localOff, lfh, 30) ||
            ff_rd32(lfh) != 0x04034b50u) {
            free(cd);
            return -1;
        }
        uint64_t dataOff = localOff + 30 + ff_rd16(lfh + 26) + ff_rd16(lfh + 28);
        if (dataOff + compSize > sliceSize) { free(cd); return -1; }

        /* Build UTF-16 destination path */
        char relBuf[1024];
        if (relLen >= sizeof(relBuf)) { free(cd); return -1; }
        memcpy(relBuf, relName, relLen);
        relBuf[relLen] = '\0';
        for (size_t k = 0; k < relLen; k++) if (relBuf[k] == '/') relBuf[k] = '\\';

        wchar_t relW[1024];
        if (MultiByteToWideChar(CP_UTF8, 0, relBuf, -1, relW, 1024) <= 0) { free(cd); return -1; }

        wchar_t outPath[4096];
        if (_snwprintf(outPath, 4096, L"%ls\\%ls", destRootW, relW) <= 0) { free(cd); return -1; }
        ff_ensure_parent_dirs_w(outPath);

        uint8_t *compBuf = compSize > 0 ? (uint8_t *)malloc((size_t)compSize) : NULL;
        if (compSize > 0 && (!compBuf || !ff_read_at(hFile, sliceOffset + dataOff, compBuf, (uint32_t)compSize))) {
            free(compBuf);
            free(cd);
            return -1;
        }

        uint8_t *outBuf = NULL;
        size_t outLen = 0;
        if (method == 0) {
            outBuf = compBuf;
            outLen = (size_t)compSize;
        } else {
            outBuf = uncompSize > 0 ? (uint8_t *)malloc((size_t)uncompSize) : (uint8_t *)malloc(1);
            if (!outBuf || !ff_inflate_buffer(compBuf, (size_t)compSize, outBuf, (size_t)uncompSize, &outLen) ||
                outLen != (size_t)uncompSize) {
                free(compBuf);
                free(outBuf);
                free(cd);
                return -1;
            }
            free(compBuf);
        }

        uint32_t actualCrc = outLen > 0 ? ff_crc32_update(0u, outBuf, outLen) : 0u;
        if (actualCrc != expectedCrc) {
            free(outBuf);
            free(cd);
            return -1;
        }

        HANDLE hOut = CreateFileW(outPath, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
        if (hOut == INVALID_HANDLE_VALUE) {
            free(outBuf);
            free(cd);
            return -1;
        }
        int writeOk = outLen == 0 ? 1 : ff_write_all(hOut, outBuf, outLen);
        CloseHandle(hOut);
        free(outBuf);
        if (!writeOk) { free(cd); return -1; }

        extracted++;
    }

    free(cd);
    return extracted;
}

#endif /* FUFUCODE_ZIP_INFLATE_H */
