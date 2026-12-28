fetch("/api/payment/deposit-info")
    .then(function (r) { return r.json(); })
    .then(function (r) { if (r.data && String(r.data.chainId) === "80002") document.getElementById("testnet").hidden = false; })
    .catch(function () { /* the page works without it */ });
