// SPDX-License-Identifier: MIT
pragma solidity ^0.8.24;

import {Test} from "forge-std/Test.sol";
import {ERC20} from "@openzeppelin/contracts/token/ERC20/ERC20.sol";
import {IERC20} from "@openzeppelin/contracts/token/ERC20/IERC20.sol";
import {IERC20Errors} from "@openzeppelin/contracts/interfaces/draft-IERC6093.sol";
import {Ownable} from "@openzeppelin/contracts/access/Ownable.sol";
import {ReentrancyGuard} from "@openzeppelin/contracts/utils/ReentrancyGuard.sol";
import {DeCloudPayouts} from "contracts/DeCloudPayouts.sol";
import {MockUSDC} from "../src/MockUSDC.sol";

/// Every rule of DeCloudPayouts, one test each, and the attacks it must survive.
contract DeCloudPayoutsTest is Test {
    uint256 constant USDC = 1e6;
    uint256 constant LIMIT = 1_000 * USDC;
    uint256 constant FLOAT = 100_000 * USDC;

    MockUSDC usdc;
    DeCloudPayouts payouts;
    address company = makeAddr("company wallet");
    address server = makeAddr("server key");
    address alice = makeAddr("alice");
    address bob = makeAddr("bob");
    address thief = makeAddr("thief");

    function setUp() public {
        vm.warp(1_800_000_000); // some day at 08:00 UTC
        usdc = new MockUSDC();
        payouts = new DeCloudPayouts(usdc, company, server, LIMIT);
        usdc.faucet(company, FLOAT);
        vm.prank(company);
        usdc.approve(address(payouts), type(uint256).max);
    }

    // ── Adding earnings ─────────────────────────────────────────────────────

    function test_new_earnings_wait_24_hours() public {
        _add(alice, 0, 10 * USDC);
        _assertEarnings(alice, 10 * USDC, 0, 0, 10 * USDC);
        (,,,, uint256 freeAt) = payouts.earningsOf(alice);
        assertEq(freeAt, block.timestamp + 24 hours);

        skip(24 hours - 1);
        vm.prank(alice);
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.NotEnoughEarnings.selector, 1, 0));
        payouts.withdraw(1);

        skip(1);
        _assertEarnings(alice, 10 * USDC, 0, 10 * USDC, 0);
        _withdraw(alice, 10 * USDC);
        assertEq(usdc.balanceOf(alice), 10 * USDC);
    }

    function test_new_earnings_leave_a_public_receipt() public {
        DeCloudPayouts.Line[] memory lines = new DeCloudPayouts.Line[](1);
        lines[0].payee = alice;
        lines[0].amount = 45;
        for (uint128 i = 0; i < 9; ++i) {
            lines[0].parts[i] = i + 1;
        }
        vm.expectEmit(address(payouts));
        emit DeCloudPayouts.EarningsAdded(alice, 0, 45, lines[0].parts, block.timestamp + 24 hours);
        vm.prank(server);
        payouts.addEarnings(lines);
        assertEq(payouts.totalAdded(), 45);
    }

    function test_only_the_server_key_adds_earnings() public {
        DeCloudPayouts.Line[] memory lines = _line(alice, 0, 1);
        address[3] memory others = [company, alice, thief];
        for (uint256 i = 0; i < others.length; ++i) {
            vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.OnlyServerKey.selector, others[i]));
            vm.prank(others[i]);
            payouts.addEarnings(lines);
        }
    }

    function test_a_line_that_makes_no_sense_fails_the_whole_list() public {
        DeCloudPayouts.Line[] memory lines = new DeCloudPayouts.Line[](2);
        lines[0] = _line(alice, 0, 5)[0];

        lines[1] = _line(bob, 0, 5)[0];
        lines[1].parts[3] = 1; // adds up to 6
        _expectBadLine(lines, 1);

        lines[1] = _line(bob, 0, 0)[0];
        _expectBadLine(lines, 1);

        lines[1] = _line(address(0), 0, 5)[0];
        _expectBadLine(lines, 1);

        _assertEarnings(alice, 0, 0, 0, 0);
    }

    function test_parts_can_not_add_up_by_overflowing() public {
        DeCloudPayouts.Line[] memory lines = _line(alice, 0, 5);
        lines[0].parts[0] = type(uint128).max;
        lines[0].parts[1] = 6; // 2^128 + 5
        _expectBadLine(lines, 0);
    }

    function test_a_supplier_still_waiting_is_skipped_and_the_others_are_not() public {
        _add(alice, 0, 5);
        DeCloudPayouts.Line[] memory lines = new DeCloudPayouts.Line[](2);
        lines[0] = _line(alice, 5, 7)[0];
        lines[1] = _line(bob, 0, 3)[0];
        vm.prank(server);
        payouts.addEarnings(lines);
        _assertEarnings(alice, 5, 0, 0, 5);
        _assertEarnings(bob, 3, 0, 0, 3);
        assertEq(payouts.totalAdded(), 8);

        skip(24 hours);
        _add(alice, 5, 7);
        _assertEarnings(alice, 12, 0, 5, 7);
    }

    function test_the_same_list_twice_counts_once() public {
        _add(alice, 0, 5);
        skip(24 hours);
        _add(alice, 0, 5); // a server restored from an old backup says the same again
        _assertEarnings(alice, 5, 0, 5, 0);
        assertEq(payouts.totalAdded(), 5);
    }

    function test_the_same_supplier_twice_in_a_list_counts_once() public {
        DeCloudPayouts.Line[] memory lines = new DeCloudPayouts.Line[](2);
        lines[0] = _line(alice, 0, 5)[0];
        lines[1] = _line(alice, 0, 5)[0];
        vm.prank(server);
        payouts.addEarnings(lines);
        _assertEarnings(alice, 5, 0, 0, 5);
        assertEq(payouts.totalAdded(), 5);
    }

    function test_an_amount_that_would_overflow_an_account_is_refused() public {
        _add(alice, 0, type(uint128).max);
        skip(24 hours);
        _expectBadLine(_line(alice, type(uint128).max, 1), 0);
        _assertEarnings(alice, type(uint128).max, 0, type(uint128).max, 0);
    }

    // ── Withdrawing ─────────────────────────────────────────────────────────

    function test_a_supplier_withdraws_in_parts_and_never_more_than_earned() public {
        _add(alice, 0, 10 * USDC);
        _add(bob, 0, 10 * USDC);
        skip(24 hours);

        _withdraw(alice, 4 * USDC);
        _withdraw(alice, 6 * USDC);
        _assertEarnings(alice, 10 * USDC, 10 * USDC, 0, 0);
        vm.prank(alice);
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.NotEnoughEarnings.selector, 1, 0));
        payouts.withdraw(1);

        vm.prank(alice);
        vm.expectRevert(DeCloudPayouts.ZeroAmount.selector);
        payouts.withdraw(0);

        assertEq(usdc.balanceOf(alice), 10 * USDC);
        assertEq(usdc.balanceOf(company), FLOAT - 10 * USDC);
        assertEq(usdc.balanceOf(address(payouts)), 0);
        assertEq(payouts.totalWithdrawn(), 10 * USDC);
        _assertEarnings(bob, 10 * USDC, 0, 10 * USDC, 0);
    }

    function test_withdrawing_while_newer_earnings_wait() public {
        _add(alice, 0, 5);
        skip(24 hours);
        _add(alice, 5, 7);
        _withdraw(alice, 3);
        _assertEarnings(alice, 12, 3, 2, 7);
        skip(24 hours);
        _withdraw(alice, 9);
        _assertEarnings(alice, 12, 12, 0, 0);
    }

    function test_the_daily_limit_counts_all_suppliers_together() public {
        _add(alice, 0, 900 * USDC);
        _add(bob, 0, 900 * USDC);
        skip(24 hours);

        _withdraw(alice, 900 * USDC);
        assertEq(payouts.leftToday(), 100 * USDC);
        vm.prank(bob);
        vm.expectRevert(
            abi.encodeWithSelector(DeCloudPayouts.DailyLimitReached.selector, 101 * USDC, 100 * USDC)
        );
        payouts.withdraw(101 * USDC);
        _withdraw(bob, 100 * USDC);
        assertEq(payouts.leftToday(), 0);

        // A new UTC day.
        vm.warp((block.timestamp / 1 days + 1) * 1 days - 1);
        assertEq(payouts.leftToday(), 0);
        skip(1);
        assertEq(payouts.leftToday(), LIMIT);
        _withdraw(bob, 800 * USDC);
        assertEq(payouts.leftToday(), 200 * USDC);
    }

    function test_the_company_wallet_changes_the_daily_limit_at_once() public {
        _add(alice, 0, 900 * USDC);
        skip(24 hours);
        _withdraw(alice, 500 * USDC);

        vm.prank(company);
        payouts.setDailyLimit(300 * USDC); // below what was withdrawn today
        assertEq(payouts.leftToday(), 0);

        vm.prank(company);
        payouts.setDailyLimit(700 * USDC);
        assertEq(payouts.leftToday(), 200 * USDC);
        _withdraw(alice, 200 * USDC);
    }

    function test_a_withdrawal_the_company_wallet_can_not_pay_changes_nothing() public {
        _add(alice, 0, 10 * USDC);
        skip(24 hours);

        vm.prank(company);
        usdc.approve(address(payouts), 9 * USDC);
        vm.prank(alice);
        vm.expectRevert(
            abi.encodeWithSelector(
                IERC20Errors.ERC20InsufficientAllowance.selector, address(payouts), 9 * USDC, 10 * USDC
            )
        );
        payouts.withdraw(10 * USDC);

        vm.startPrank(company);
        usdc.approve(address(payouts), type(uint256).max);
        usdc.transfer(thief, FLOAT);
        vm.stopPrank();
        vm.prank(alice);
        vm.expectRevert(
            abi.encodeWithSelector(IERC20Errors.ERC20InsufficientBalance.selector, company, 0, 10 * USDC)
        );
        payouts.withdraw(10 * USDC);

        _assertEarnings(alice, 10 * USDC, 0, 10 * USDC, 0);
        assertEq(payouts.leftToday(), LIMIT);
        assertEq(payouts.totalWithdrawn(), 0);

        usdc.faucet(company, 10 * USDC);
        _withdraw(alice, 10 * USDC);
    }

    // ── Company wallet ──────────────────────────────────────────────────────

    function test_only_the_company_wallet_changes_settings() public {
        address[3] memory others = [server, alice, thief];
        for (uint256 i = 0; i < others.length; ++i) {
            bytes memory refused = abi.encodeWithSelector(Ownable.OwnableUnauthorizedAccount.selector, others[i]);
            vm.startPrank(others[i]);
            vm.expectRevert(refused);
            payouts.setServerKey(others[i]);
            vm.expectRevert(refused);
            payouts.setDailyLimit(1);
            vm.expectRevert(refused);
            payouts.emergencyStop();
            vm.expectRevert(refused);
            payouts.transferOwnership(others[i]);
            vm.expectRevert(refused);
            payouts.renounceOwnership();
            vm.stopPrank();
        }
    }

    function test_the_company_wallet_can_not_be_given_up_by_mistake() public {
        vm.prank(company);
        vm.expectRevert(DeCloudPayouts.CannotRenounce.selector);
        payouts.renounceOwnership();

        // A new wallet must accept, which proves that somebody has its key.
        vm.prank(company);
        payouts.transferOwnership(bob);
        assertEq(payouts.owner(), company);
        vm.prank(bob);
        payouts.acceptOwnership();
        assertEq(payouts.owner(), bob);
    }

    function test_after_a_change_of_company_wallet_the_new_one_pays() public {
        _add(alice, 0, 10 * USDC);
        skip(24 hours);
        vm.prank(company);
        payouts.transferOwnership(bob);
        vm.startPrank(bob);
        payouts.acceptOwnership();
        usdc.approve(address(payouts), 10 * USDC);
        vm.stopPrank();
        usdc.faucet(bob, 10 * USDC);

        _withdraw(alice, 10 * USDC);
        assertEq(usdc.balanceOf(company), FLOAT);
        assertEq(usdc.balanceOf(bob), 0);
    }

    function test_a_token_must_exist() public {
        address nothing = makeAddr("nothing here");
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.NotAToken.selector, nothing));
        new DeCloudPayouts(IERC20(nothing), company, server, LIMIT);
    }

    // ── Emergency stop ──────────────────────────────────────────────────────

    function test_an_emergency_stop_calls_off_what_waits_and_nothing_else() public {
        _add(alice, 0, 5);
        skip(24 hours);
        _add(alice, 5, 7);
        _add(bob, 0, 9);

        vm.expectEmit(address(payouts));
        emit DeCloudPayouts.EmergencyStopped(0);
        vm.prank(company);
        payouts.emergencyStop();

        assertEq(payouts.serverKey(), address(0));
        assertEq(payouts.round(), 1);
        _assertEarnings(alice, 5, 0, 5, 0);
        _assertEarnings(bob, 0, 0, 0, 0);

        // Waiting longer does not bring it back.
        skip(48 hours);
        _assertEarnings(alice, 5, 0, 5, 0);
        _assertEarnings(bob, 0, 0, 0, 0);
        _withdraw(alice, 5);
    }

    function test_after_an_emergency_stop_the_honest_earnings_are_added_again() public {
        _add(alice, 0, 5);
        vm.prank(company);
        payouts.emergencyStop();
        vm.prank(company);
        payouts.setServerKey(server);

        // At once, even in the same second.
        _add(alice, 0, 4);
        _assertEarnings(alice, 4, 0, 0, 4);
        skip(24 hours);
        _withdraw(alice, 4);
        assertEq(payouts.totalAdded(), 9);
    }

    function test_earnings_whose_wait_ends_with_the_emergency_stop_are_kept() public {
        _add(alice, 0, 5);
        skip(24 hours);
        vm.prank(company);
        payouts.emergencyStop();
        _assertEarnings(alice, 5, 0, 5, 0);
    }

    /// The trap of remembering only the last emergency stop: what the first one
    /// called off would count as "wait was over" at the time of the second.
    function test_a_second_emergency_stop_does_not_bring_back_what_the_first_called_off() public {
        _add(alice, 0, 5);
        skip(1 hours);
        vm.prank(company);
        payouts.emergencyStop();
        skip(30 hours);
        vm.prank(company);
        payouts.emergencyStop();
        _assertEarnings(alice, 0, 0, 0, 0);
    }

    // ── Attacks ─────────────────────────────────────────────────────────────

    function test_attack_stolen_server_key_noticed_within_a_day() public {
        _add(alice, 0, 50 * USDC);
        skip(24 hours);
        _add(thief, 0, uint128(FLOAT));
        skip(23 hours);

        vm.prank(company);
        payouts.emergencyStop();
        skip(48 hours);

        vm.prank(thief);
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.NotEnoughEarnings.selector, 1, 0));
        payouts.withdraw(1);
        vm.prank(server);
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.OnlyServerKey.selector, server));
        payouts.addEarnings(new DeCloudPayouts.Line[](0));
        _withdraw(alice, 50 * USDC);
    }

    function test_attack_stolen_server_key_not_noticed_costs_the_daily_limit() public {
        _add(thief, 0, uint128(FLOAT));
        skip(24 hours);
        for (uint256 i = 0; i < 3; ++i) {
            _withdraw(thief, LIMIT);
            vm.prank(thief);
            vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.DailyLimitReached.selector, 1, 0));
            payouts.withdraw(1);
            skip(24 hours);
        }
        assertEq(usdc.balanceOf(thief), 3 * LIMIT);

        // The last resort of the company wallet: nothing leaves without its approval.
        vm.prank(company);
        usdc.approve(address(payouts), 0);
        vm.prank(thief);
        vm.expectRevert();
        payouts.withdraw(1);
    }

    function test_attack_calling_back_during_a_withdrawal() public {
        CallbackToken token = new CallbackToken();
        payouts = new DeCloudPayouts(token, company, server, LIMIT);
        token.mint(company, 100);
        vm.prank(company);
        token.approve(address(payouts), 100);
        Reentrant attacker = new Reentrant(payouts);
        _add(address(attacker), 0, 60);
        skip(24 hours);

        // Half of it, and the other half again from inside the transfer: refused, though it has earned it.
        attacker.attack(30);
        assertEq(attacker.refusal(), abi.encodeWithSelector(ReentrancyGuard.ReentrancyGuardReentrantCall.selector));
        assertEq(token.balanceOf(address(attacker)), 30);
        _assertEarnings(address(attacker), 60, 30, 30, 0);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    function _line(address payee, uint128 before, uint128 amount)
        private
        pure
        returns (DeCloudPayouts.Line[] memory lines)
    {
        lines = new DeCloudPayouts.Line[](1);
        lines[0].payee = payee;
        lines[0].earnedBefore = before;
        lines[0].amount = amount;
        lines[0].parts[0] = amount;
    }

    function _add(address payee, uint256 before, uint256 amount) private {
        DeCloudPayouts.Line[] memory lines = _line(payee, uint128(before), uint128(amount));
        vm.prank(server);
        payouts.addEarnings(lines);
    }

    function _withdraw(address payee, uint256 amount) private {
        vm.prank(payee);
        payouts.withdraw(amount);
    }

    function _expectBadLine(DeCloudPayouts.Line[] memory lines, uint256 index) private {
        vm.expectRevert(abi.encodeWithSelector(DeCloudPayouts.BadLine.selector, index));
        vm.prank(server);
        payouts.addEarnings(lines);
    }

    function _assertEarnings(address payee, uint256 earned, uint256 withdrawn, uint256 available, uint256 waiting)
        private
        view
    {
        (uint256 e, uint256 w, uint256 a, uint256 p,) = payouts.earningsOf(payee);
        assertEq(e, earned, "earned");
        assertEq(w, withdrawn, "withdrawn");
        assertEq(a, available, "available");
        assertEq(p, waiting, "waiting");
    }
}

/// A token that tells the receiver about a transfer while it is still going on.
contract CallbackToken is ERC20 {
    constructor() ERC20("Callback", "CB") {}

    function mint(address to, uint256 amount) external {
        _mint(to, amount);
    }

    function transferFrom(address from, address to, uint256 amount) public override returns (bool) {
        super.transferFrom(from, to, amount);
        Reentrant(to).received(amount);
        return true;
    }
}

contract Reentrant {
    DeCloudPayouts private immutable _payouts;
    bytes public refusal;

    constructor(DeCloudPayouts payouts) {
        _payouts = payouts;
    }

    function attack(uint256 amount) external {
        _payouts.withdraw(amount);
    }

    function received(uint256 amount) external {
        try _payouts.withdraw(amount) {}
        catch (bytes memory reason) {
            refusal = reason;
        }
    }
}
