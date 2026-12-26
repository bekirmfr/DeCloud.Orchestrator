// SPDX-License-Identifier: MIT
pragma solidity ^0.8.24;

import {IERC20} from "@openzeppelin/contracts/token/ERC20/IERC20.sol";
import {SafeERC20} from "@openzeppelin/contracts/token/ERC20/utils/SafeERC20.sol";
import {Ownable, Ownable2Step} from "@openzeppelin/contracts/access/Ownable2Step.sol";
import {ReentrancyGuard} from "@openzeppelin/contracts/utils/ReentrancyGuard.sol";

/**
 * @title DeCloudPayouts
 * @notice What the company owes its suppliers (node operators, holders of disk
 * copies, template authors), and the way they collect it.
 *
 * The contract holds numbers, never USDC. The money stays in the company wallet,
 * which owns this contract, until a supplier withdraws: then it goes straight
 * from the company wallet to the supplier. The company wallet must have approved
 * this contract for USDC; that approval is the most that can ever leave it.
 *
 * Two keys, on purpose:
 *   server key      adds earnings. It can not move money or change a setting.
 *   company wallet  the owner. Sets the server key and the daily limit, and can
 *                   call off everything that is still waiting. It can not touch
 *                   earnings whose wait is over.
 *
 * What a stolen server key can do is limited by two rules:
 *   - new earnings wait 24 hours before they can be withdrawn. Within that time
 *     the company wallet can call them off with {emergencyStop}.
 *   - all withdrawals of one day (UTC) together stay within {dailyLimit}.
 *
 * There is no upgrade, no pause and no function that takes money or earnings
 * away from a supplier.
 */
// Waits and days are measured with the block time, which a validator can move by
// seconds at most: nothing here depends on seconds.
// slither-disable-start timestamp
contract DeCloudPayouts is Ownable2Step, ReentrancyGuard {
    using SafeERC20 for IERC20;

    /// @notice How long new earnings wait before they can be withdrawn.
    uint256 public constant WAIT = 24 hours;

    /**
     * What earnings are made of, in the order of {Line.parts}:
     * 0 CPU, 1 memory, 2 disk, 3 bandwidth, 4 GPU, 5 storage copies,
     * 6 template fee, 7 relay, 8 not recorded.
     */
    uint256 public constant PARTS = 9;

    /// @notice One supplier's new earnings, after the platform fee. USDC, 6 decimals.
    struct Line {
        address payee;
        /// What the server believes the supplier has earned here so far. If the
        /// contract disagrees the line is skipped, so nothing is added twice.
        uint128 earnedBefore;
        uint128 amount;
        /// What the amount is made of. Must add up to it.
        uint128[PARTS] parts;
    }

    struct Account {
        /// Everything whose wait was over when we last looked, withdrawn or not.
        uint128 settled;
        uint128 withdrawn;
        /// The newest earnings: waiting, free to withdraw, or called off,
        /// depending on the time and on `round`.
        uint128 latest;
        uint64 latestAt;
        uint64 round;
    }

    IERC20 public immutable usdc;

    /// @notice The only address that can add earnings. Zero after an emergency stop.
    address public serverKey;

    /// @notice Most USDC that all suppliers together can withdraw per day (UTC).
    uint256 public dailyLimit;
    uint256 private _day;
    uint256 private _withdrawnOnDay;

    /// @notice Goes up by one with every emergency stop.
    uint64 public round;
    /// @notice When a round was ended by an emergency stop.
    mapping(uint64 round => uint256 time) public stoppedAt;

    /// @notice Everything ever added, called off or not. Never goes down.
    uint256 public totalAdded;
    /// @notice Everything ever withdrawn.
    uint256 public totalWithdrawn;

    mapping(address payee => Account) private _accounts;

    /// @notice The receipt of new earnings.
    event EarningsAdded(
        address indexed payee, uint64 indexed round, uint256 amount, uint128[PARTS] parts, uint256 freeAt
    );
    event Withdrawn(address indexed payee, uint256 amount);
    event ServerKeySet(address indexed serverKey);
    event DailyLimitSet(uint256 dailyLimit);
    /// @notice Everything added in this round that was still waiting is called off.
    event EmergencyStopped(uint64 indexed round);

    error OnlyServerKey(address caller);
    error BadLine(uint256 index);
    error ZeroAmount();
    error NotEnoughEarnings(uint256 asked, uint256 available);
    error DailyLimitReached(uint256 asked, uint256 leftToday);
    error CannotRenounce();
    error NotAToken(address usdc);

    constructor(IERC20 usdc_, address companyWallet, address serverKey_, uint256 dailyLimit_) Ownable(companyWallet) {
        if (address(usdc_).code.length == 0) revert NotAToken(address(usdc_));
        usdc = usdc_;
        _setServerKey(serverKey_);
        _setDailyLimit(dailyLimit_);
    }

    // ── Server key ──────────────────────────────────────────────────────────

    /**
     * @notice Add new earnings, one line per supplier.
     *
     * A line is skipped, without an event, when the supplier's earlier earnings
     * are still waiting or when `earnedBefore` is not what this contract has.
     * A line that makes no sense makes the whole call fail.
     */
    function addEarnings(Line[] calldata lines) external {
        if (msg.sender != serverKey) revert OnlyServerKey(msg.sender);

        uint64 currentRound = round;
        uint256 added = 0;
        for (uint256 i = 0; i < lines.length; ++i) {
            Line calldata line = lines[i];
            if (line.payee == address(0) || line.amount == 0 || _sum(line.parts) != line.amount) revert BadLine(i);

            Account storage account = _accounts[line.payee];
            (uint128 settled, uint128 waiting) = _split(account);
            if (waiting != 0 || line.earnedBefore != settled) continue;

            // Together they must fit, or the supplier's account could not be read any more.
            if (line.amount > type(uint128).max - settled) revert BadLine(i);

            account.settled = settled;
            account.latest = line.amount;
            account.latestAt = uint64(block.timestamp);
            account.round = currentRound;
            added += line.amount;
            emit EarningsAdded(line.payee, currentRound, line.amount, line.parts, block.timestamp + WAIT);
        }
        totalAdded += added;
    }

    // ── Suppliers ───────────────────────────────────────────────────────────

    /// @notice Withdraw your own earnings, all or a part, to your own wallet.
    function withdraw(uint256 amount) external nonReentrant {
        if (amount == 0) revert ZeroAmount();

        Account storage account = _accounts[msg.sender];
        (uint128 settled,) = _split(account);
        uint256 available = settled - account.withdrawn;
        if (amount > available) revert NotEnoughEarnings(amount, available);

        uint256 left = leftToday();
        if (amount > left) revert DailyLimitReached(amount, left);

        uint256 today = _today();
        if (_day != today) {
            _day = today;
            _withdrawnOnDay = 0;
        }
        _withdrawnOnDay += amount;
        // Fits: amount is at most `settled`, which is a uint128.
        account.withdrawn += uint128(amount);
        totalWithdrawn += amount;
        emit Withdrawn(msg.sender, amount);

        // The payer is always the company wallet, which approved this contract for it.
        // slither-disable-next-line arbitrary-send-erc20
        usdc.safeTransferFrom(owner(), msg.sender, amount);
    }

    // ── Company wallet ──────────────────────────────────────────────────────

    /// @notice Set the key that can add earnings. Zero: nobody can.
    function setServerKey(address serverKey_) external onlyOwner {
        _setServerKey(serverKey_);
    }

    function setDailyLimit(uint256 dailyLimit_) external onlyOwner {
        _setDailyLimit(dailyLimit_);
    }

    /**
     * @notice The server key is stolen: remove it and call off everything that is
     * still waiting. Costs the same however much that is. Earnings whose wait is
     * over are not touched. The server adds the honest ones again afterwards.
     */
    function emergencyStop() external onlyOwner {
        uint64 ended = round;
        stoppedAt[ended] = block.timestamp;
        round = ended + 1;
        _setServerKey(address(0));
        emit EmergencyStopped(ended);
    }

    /// @notice Not possible: without an owner nobody could be paid.
    function renounceOwnership() public view override onlyOwner {
        revert CannotRenounce();
    }

    // ── Reading ─────────────────────────────────────────────────────────────

    /**
     * @notice One supplier's earnings.
     * @return earned everything earned here so far, waiting included, called off excluded
     * @return withdrawn the part of it already withdrawn
     * @return available the part that can be withdrawn now, within {leftToday}
     * @return waiting the part whose wait is not over
     * @return freeAt when `waiting` can be withdrawn; 0 when nothing is waiting
     */
    function earningsOf(address payee)
        external
        view
        returns (uint256 earned, uint256 withdrawn, uint256 available, uint256 waiting, uint256 freeAt)
    {
        Account storage account = _accounts[payee];
        (uint128 settled, uint128 stillWaiting) = _split(account);
        withdrawn = account.withdrawn;
        waiting = stillWaiting;
        available = settled - withdrawn;
        earned = uint256(settled) + waiting;
        freeAt = stillWaiting == 0 ? 0 : account.latestAt + WAIT;
    }

    /// @notice What all suppliers together can still withdraw today (UTC).
    function leftToday() public view returns (uint256) {
        // Whole days are compared, so equality is right.
        // slither-disable-next-line incorrect-equality
        uint256 used = _day == _today() ? _withdrawnOnDay : 0;
        return used >= dailyLimit ? 0 : dailyLimit - used;
    }

    // ── Internal ────────────────────────────────────────────────────────────

    /// @dev An account's earnings now: those whose wait is over, and those still waiting.
    function _split(Account storage account) private view returns (uint128 settled, uint128 waiting) {
        settled = account.settled;
        uint128 latest = account.latest;
        if (latest == 0) return (settled, 0);

        uint256 freeAt = account.latestAt + WAIT;
        if (account.round != round && stoppedAt[account.round] < freeAt) return (settled, 0); // called off
        if (block.timestamp < freeAt) return (settled, latest);
        return (settled + latest, 0);
    }

    function _sum(uint128[PARTS] calldata parts) private pure returns (uint256 sum) {
        for (uint256 i = 0; i < PARTS; ++i) {
            sum += parts[i];
        }
    }

    function _today() private view returns (uint256) {
        return block.timestamp / 1 days;
    }

    function _setServerKey(address serverKey_) private {
        // Zero is allowed: it means that nobody can add earnings.
        // slither-disable-next-line missing-zero-check
        serverKey = serverKey_;
        emit ServerKeySet(serverKey_);
    }

    function _setDailyLimit(uint256 dailyLimit_) private {
        dailyLimit = dailyLimit_;
        emit DailyLimitSet(dailyLimit_);
    }
}
// slither-disable-end timestamp
