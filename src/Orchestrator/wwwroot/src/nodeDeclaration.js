// The only text sign.html may sign: the declaration that `decloud register` writes
// (create_signing_message in the node agent's cli/cli-decloud-node). Anyone can put
// text in a link to this page, so the whole text has to match. If that function
// changes its text, change this first.
const DECLARATION = new RegExp(`^DeCloud Node Declaration

Country:    (?<country>[A-Z]{2})
Region:     (?<region>[A-Za-z0-9._-]{1,64})
Machine ID: (?<machineId>[A-Za-z0-9-]{1,64})
Wallet:     (?<wallet>0x[0-9a-fA-F]{40})
Terms of Service version: (?<termsVersion>[A-Za-z0-9._-]{1,32})
Terms of Service hash: [0-9a-fA-F]{64}
Timestamp:  \\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}Z

This signature attests that the operator of this wallet declares
the above DeCloud node to be located in the stated country and
network region, and that the operator has read and accepts the
DeCloud Terms of Service identified above\\. The orchestrator will
use this declaration for jurisdictional placement of tenant
workloads\\.$`);

export const sameWallet = (a, b) => !!a && !!b && a.toLowerCase() === b.toLowerCase();

/**
 * Reads the page's link (?message=<base64>&wallet=0x...).
 * Returns { message, country, region, machineId, wallet, termsVersion }, or null when
 * the link holds anything else than a node declaration for its own wallet.
 */
export function readDeclaration(search) {
    const params = new URLSearchParams(search);
    let message;
    try {
        message = atob(params.get('message') || '');
    } catch {
        return null;
    }
    const fields = DECLARATION.exec(message)?.groups;
    const linkWallet = params.get('wallet');
    if (!fields || (linkWallet && !sameWallet(linkWallet, fields.wallet))) return null;
    return { message, ...fields };
}
