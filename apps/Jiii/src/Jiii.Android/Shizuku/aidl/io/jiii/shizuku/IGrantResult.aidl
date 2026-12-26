package io.jiii.shizuku;

oneway interface IGrantResult {
    void onComplete(String operationId, int status);
}
